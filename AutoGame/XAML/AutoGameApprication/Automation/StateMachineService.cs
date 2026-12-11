using System.Collections.Concurrent;

namespace AutoGameApprication.Automation;

public sealed class StateMachineService : IDisposable
{
    private readonly BlockingCollection<VisionResult> _input;
    private readonly BlockingCollection<IControllerCommand> _commands;
    private readonly SharedGameState _sharedState;
    private readonly CancellationTokenSource _stop = new();
    private readonly TimeSpan _recognitionTimeout;
    private Thread? _thread;
    private GameState _currentState = GameState.GetEggPower;
    private DateTimeOffset _lastRecognized = DateTimeOffset.UtcNow;
    private bool _initialActionSent;

    public StateMachineService(
        BlockingCollection<VisionResult> input,
        BlockingCollection<IControllerCommand> commands,
        SharedGameState sharedState,
        TimeSpan? recognitionTimeout = null)
    {
        _input = input;
        _commands = commands;
        _sharedState = sharedState;
        _recognitionTimeout = recognitionTimeout ?? TimeSpan.FromSeconds(10);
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
                if (result.Confidence > 0)
                {
                    _lastRecognized = DateTimeOffset.UtcNow;
                }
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
        if (result.IsShinyCandidate)
        {
            Fault("色違い候補を検出したため、安全のため自動操作を停止しました。");
            return;
        }

        // 最初の「孵化パワー待ち」はボタンを押さずに画面判定だけを行う段階なので、
        // 知らない画面（フィールドなど）が続いてもタイムアウトさせない。
        if (_currentState != GameState.GetEggPower
            && result.Confidence <= 0
            && DateTimeOffset.UtcNow - _lastRecognized > _recognitionTimeout)
        {
            Fault("画面認識がタイムアウトしました。");
            return;
        }

        switch (_currentState)
        {
            case GameState.GetEggPower:
                if (result.HasEggPower)
                {
                    Transition(GameState.StartPicnic, result);
                }
                break;

            case GameState.StartPicnic:
                if (result.IsPicnicOpen)
                {
                    Transition(GameState.WaitEggGeneration, result);
                }
                else
                {
                    Enqueue(new PressButtonCommand("OpenPicnic", ControllerButtons.A));
                }
                break;

            case GameState.WaitEggGeneration:
                if (!result.IsPicnicOpen)
                {
                    Fault("卵生成待機中にピクニック画面を見失いました。");
                }
                else if (result.EggCount > 0)
                {
                    Transition(GameState.SetupParty, result);
                }
                break;

            case GameState.SetupParty:
                if (!_initialActionSent)
                {
                    Enqueue(new PressButtonCommand("OpenBox", ControllerButtons.X));
                    _initialActionSent = true;
                }
                else
                {
                    Transition(GameState.PrepareHatching, result);
                }
                break;

            case GameState.PrepareHatching:
                if (result.IsBoxOpen)
                {
                    Enqueue(new PressButtonCommand("CloseBox", ControllerButtons.B));
                    Transition(GameState.Hatching, result);
                }
                break;

            case GameState.Hatching:
                if (result.IsEggHatched)
                {
                    Transition(GameState.CheckShiny, result);
                }
                else if (result.Screen == GameScreen.Overworld)
                {
                    Enqueue(new MoveStickCommand(0x00, 0x80, 500));
                }
                break;

            case GameState.CheckShiny:
                if (!result.IsShinyCandidate)
                {
                    Enqueue(new PressButtonCommand("ReleasePokemon", ControllerButtons.B));
                    Transition(GameState.RefillEgg, result);
                }
                break;

            case GameState.RefillEgg:
                if (result.EggCount > 0)
                {
                    Transition(GameState.Hatching, result);
                }
                else
                {
                    Transition(GameState.GetEggPower, result);
                }
                break;

            case GameState.Stopped:
            case GameState.Completed:
            case GameState.Faulted:
                break;
        }
    }

    private void Transition(GameState nextState, VisionResult result)
    {
        if (_currentState != nextState)
        {
            AppLog.Write($"自動孵化状態: {_currentState} -> {nextState}");
        }

        _currentState = nextState;
        _sharedState.Update(_currentState, result);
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
