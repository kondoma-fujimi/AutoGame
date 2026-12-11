using System.Collections.Concurrent;
using OpenCvSharp;

namespace AutoGameApprication.Automation;

public sealed class OpenCvVisionAnalyzer : IVisionAnalyzer
{
    public VisionResult Analyze(FramePacket frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (frame.Frame.Empty())
        {
            return VisionResult.Unknown(DateTimeOffset.UtcNow, "空のフレームです。");
        }

        using var gray = new Mat();
        using var edges = new Mat();
        Cv2.CvtColor(frame.Frame, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Canny(gray, edges, 80, 160);

        Scalar mean = Cv2.Mean(gray);
        double edgePixels = Cv2.CountNonZero(edges);
        double totalPixels = Math.Max(1, edges.Rows * edges.Cols);
        double edgeRatio = edgePixels / totalPixels;
        string diagnostic = $"frame={frame.Frame.Width}x{frame.Frame.Height}, brightness={mean.Val0:F1}, edgeRatio={edgeRatio:F4}";

        return VisionResult.Unknown(DateTimeOffset.UtcNow, diagnostic);
    }
}

public sealed class VisionService : IDisposable
{
    private readonly BlockingCollection<FramePacket> _input;
    private readonly BlockingCollection<VisionResult> _output;
    private readonly IVisionAnalyzer _analyzer;
    private readonly CancellationTokenSource _stop = new();
    private static readonly TimeSpan LogInterval = TimeSpan.FromSeconds(1);
    private Thread? _thread;
    private GameScreen? _lastLoggedScreen;
    private DateTimeOffset _lastLoggedAt;

    public VisionService(
        BlockingCollection<FramePacket> input,
        BlockingCollection<VisionResult> output,
        IVisionAnalyzer analyzer)
    {
        _input = input;
        _output = output;
        _analyzer = analyzer;
    }

    public void Start()
    {
        if (_thread is not null)
        {
            throw new InvalidOperationException("VisionServiceは既に開始されています。");
        }

        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "AutoGame-Vision"
        };
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            foreach (FramePacket frame in _input.GetConsumingEnumerable(_stop.Token))
            {
                using (frame)
                {
                    if (_output.IsAddingCompleted)
                    {
                        AppLog.Write("自動操作が停止したため、画面判定を終了します。");
                        break;
                    }

                    VisionResult result = _analyzer.Analyze(frame, _stop.Token);
                    WriteLog(result);
                    try
                    {
                        // 満杯のとき（状態遷移側が処理中）は、この結果を使わずに次のフレームへ進む。
                        _output.TryAdd(result);
                    }
                    catch (InvalidOperationException)
                    {
                        AppLog.Write("自動操作が停止したため、画面判定を終了します。");
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            AppLog.Write($"Visionスレッドエラー: {exception.Message}");
        }
        finally
        {
            _output.CompleteAdding();
            // 前段（キャプチャ）にも終了を知らせる。
            _input.CompleteAdding();
        }
    }

    // 毎フレーム書くとログが流れてしまうので、画面が変わったときと、1秒に1回だけ書く。
    private void WriteLog(VisionResult result)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (result.Screen == _lastLoggedScreen && now - _lastLoggedAt < LogInterval)
        {
            return;
        }

        _lastLoggedScreen = result.Screen;
        _lastLoggedAt = now;
        string detail = result.Diagnostic is { } diagnostic && diagnostic.StartsWith("screen=", StringComparison.Ordinal)
            ? diagnostic
            : $"screen={result.Screen}, confidence={result.Confidence:F2}, eggs={result.EggCount}, {result.Diagnostic}";
        AppLog.Write($"Vision結果: {detail}");
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (_thread is not null && _thread != Thread.CurrentThread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }

        while (_input.TryTake(out FramePacket? frame))
        {
            frame.Dispose();
        }

        _stop.Dispose();
    }
}
