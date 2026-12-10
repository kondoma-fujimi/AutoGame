using System.Collections.Concurrent;
using AutoGameApprication.Automation.Vision;

namespace AutoGameApprication.Automation;

public sealed class AutomationRuntime : IDisposable
{
    private readonly BlockingCollection<FramePacket> _frames = new(new ConcurrentQueue<FramePacket>(), 2);
    private readonly BlockingCollection<VisionResult> _visionResults = new(new ConcurrentQueue<VisionResult>(), 2);
    private readonly BlockingCollection<IControllerCommand> _commands = new(new ConcurrentQueue<IControllerCommand>(), 32);
    private readonly IFrameSource _frameSource;
    private readonly SwitchController _controller;
    private readonly IVisionAnalyzer _analyzer;
    private readonly bool _ownsAnalyzer;
    private readonly object _syncRoot = new();
    private bool _started;
    private bool _disposed;
    private bool _sourceDisposed;
    private CaptureService? _capture;
    private VisionService? _vision;
    private StateMachineService? _stateMachine;
    private ControllerService? _controllerService;

    public AutomationRuntime(
        IFrameSource frameSource,
        SwitchController controller,
        IVisionAnalyzer? analyzer = null)
    {
        _frameSource = frameSource;
        _controller = controller;
        if (analyzer is not null)
        {
            _analyzer = analyzer;
        }
        else
        {
            _analyzer = CreateDefaultAnalyzer();
            _ownsAnalyzer = true;
        }
        SharedState = new SharedGameState();
    }

    public SharedGameState SharedState { get; }

    public bool IsRunning
    {
        get
        {
            lock (_syncRoot)
            {
                return _started && !_disposed;
            }
        }
    }

    public void Start()
    {
        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                throw new InvalidOperationException("自動処理は既に開始されています。");
            }

            _capture = new CaptureService(_frameSource, _frames);
            _vision = new VisionService(_frames, _visionResults, _analyzer);
            _stateMachine = new StateMachineService(_visionResults, _commands, SharedState);
            _controllerService = new ControllerService(_controller, _commands);

            try
            {
                _controllerService.Start();
                _stateMachine.Start();
                _vision.Start();
                _capture.Start();
                _started = true;
                AppLog.Write("自動孵化スレッドを開始しました。");
            }
            catch
            {
                StopServices();
                _started = false;
                throw;
            }
        }
    }

    public void Stop()
    {
        lock (_syncRoot)
        {
            if (!_started)
            {
                return;
            }

            StopServices();
            _started = false;
            AppLog.Write("自動孵化スレッドを停止しました。");
        }
    }

    private void StopServices()
    {
        CaptureService? capture = _capture;
        VisionService? vision = _vision;
        StateMachineService? stateMachine = _stateMachine;
        ControllerService? controllerService = _controllerService;
        _capture = null;
        _vision = null;
        _stateMachine = null;
        _controllerService = null;

        capture?.Dispose();
        if (capture is not null)
        {
            _sourceDisposed = true;
        }
        CompleteAdding(_frames);
        vision?.Dispose();
        CompleteAdding(_visionResults);
        stateMachine?.Dispose();
        CompleteAdding(_commands);
        controllerService?.Dispose();
        SharedState.Update(GameState.Stopped, SharedState.Snapshot.Vision);
    }

    private static IVisionAnalyzer CreateDefaultAnalyzer()
    {
        TemplateVisionAnalyzer? templateAnalyzer = TemplateVisionAnalyzer.TryLoadDefault(out string? error);
        if (templateAnalyzer is not null)
        {
            AppLog.Write($"画面判定テンプレートを読み込みました: {ScreenTemplateCatalog.DefaultDirectory}");
            return templateAnalyzer;
        }

        AppLog.Write($"画面判定テンプレートを使わずに起動します（{error}）。");
        return new OpenCvVisionAnalyzer();
    }

    private static void CompleteAdding<T>(BlockingCollection<T> collection)
    {
        if (!collection.IsAddingCompleted)
        {
            collection.CompleteAdding();
        }
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            StopServices();
            _started = false;
            _disposed = true;
            if (!_sourceDisposed)
            {
                _frameSource.Dispose();
                _sourceDisposed = true;
            }
            _frames.Dispose();
            _visionResults.Dispose();
            _commands.Dispose();
            if (_ownsAnalyzer && _analyzer is IDisposable disposableAnalyzer)
            {
                disposableAnalyzer.Dispose();
            }
        }
    }
}
