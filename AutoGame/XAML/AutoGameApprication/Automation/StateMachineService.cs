using System.Collections.Concurrent;

namespace AutoGameApprication.Automation;

public sealed class StateMachineService : IDisposable
{
    private readonly BlockingCollection<VisionResult> _input;
    private readonly BlockingCollection<IControllerCommand> _commands;
    private readonly SharedGameState _sharedState;
    private readonly CancellationTokenSource _stop = new();
    private readonly HatchStateMachine _machine;
    private Thread? _thread;
    private GameState _currentState = GameState.GetEggPower;

    public StateMachineService(
        BlockingCollection<VisionResult> input,
        BlockingCollection<IControllerCommand> commands,
        SharedGameState sharedState,
        TimeSpan? recognitionTimeout = null)
    {
        _input = input;
        _commands = commands;
        _sharedState = sharedState;
        _machine = new HatchStateMachine(recognitionTimeout);
    }

    public GameState CurrentState => _currentState;

    public void Start()
    {
        if (_thread is not null)
        {
            throw new InvalidOperationException("StateMachineServiceは既に開始されています。");
        }

        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "AutoGame-StateMachine"
        };
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            foreach (VisionResult result in _input.GetConsumingEnumerable(_stop.Token))
            {
                Process(result);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Fault($"StateMachineスレッドエラー: {exception.Message}");
        }
        finally
        {
            if (_currentState != GameState.Faulted)
            {
                _currentState = GameState.Stopped;
            }

            _sharedState.Update(_currentState, _sharedState.Snapshot.Vision, _sharedState.Snapshot.Error);
            _commands.CompleteAdding();
            // 前段（画面判定）にも終了を知らせる。これが無いと判定だけが動き続けていた。
            _input.CompleteAdding();
        }
    }

    private void Process(VisionResult result)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        HatchStep step = _machine.Evaluate(result, now);
        if (step.Fault is { } fault)
        {
            Fault(fault);
            return;
        }

        foreach (IControllerCommand command in step.Commands)
        {
            Enqueue(command);
        }

        _machine.Apply(step, result, now);
        if (step.Transitioned)
        {
            if (step.From != step.To)
            {
                AppLog.Write($"自動孵化状態: {step.From} -> {step.To}");
            }

            _currentState = step.To;
            _sharedState.Update(_currentState, result);
        }
    }

    private void Enqueue(IControllerCommand command)
    {
        if (_commands.IsAddingCompleted)
        {
            return;
        }

        _commands.Add(command, _stop.Token);
        AppLog.Write($"自動操作コマンド: {command.Name}");
    }

    private void Fault(string message)
    {
        AppLog.Write(message);
        _currentState = GameState.Faulted;
        _sharedState.Update(_currentState, _sharedState.Snapshot.Vision, message);
        _stop.Cancel();
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (_thread is not null && _thread != Thread.CurrentThread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }

        _stop.Dispose();
    }
}
