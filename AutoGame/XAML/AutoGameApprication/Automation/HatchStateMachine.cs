namespace AutoGameApprication.Automation;

/// <summary>
/// 1回分の判定結果に対して、自動孵化の状態遷移が「何をするか」をまとめたもの。
/// Evaluate はこれを作るだけで状態を変えないので、Debug画面で「次に何が起きるか」を先に表示できる。
/// </summary>
public sealed record HatchStep(
    GameState From,
    GameState To,
    IReadOnlyList<IControllerCommand> Commands,
    bool Transitioned,
    bool InitialActionSent,
    string? Fault)
{
    public bool IsFault => Fault is not null;
}

/// <summary>
/// 自動孵化の状態遷移のロジックだけを持つクラス。スレッドやキューには依存しない。
/// StateMachineService（AUTO）と、Debugビルドの孵化ステップ実行画面の両方から使う。
/// </summary>
public sealed class HatchStateMachine
{
    // 状態遷移図の順番（Debug画面の表示にも使う）。
    public static readonly IReadOnlyList<GameState> FlowStates = new[]
    {
        GameState.FlyToTown,
        GameState.GatherParents,
        GameState.GetEggPower,
        GameState.StartPicnic,
        GameState.WaitEggGeneration,
        GameState.SetupParty,
        GameState.PrepareHatching,
        GameState.Hatching,
        GameState.CheckShiny,
        GameState.RefillEgg
    };

    private readonly TimeSpan _recognitionTimeout;
    private DateTimeOffset _lastRecognized = DateTimeOffset.UtcNow;

    public HatchStateMachine(TimeSpan? recognitionTimeout = null)
    {
        _recognitionTimeout = recognitionTimeout ?? TimeSpan.FromSeconds(10);
    }

    public GameState State { get; private set; } = GameState.GetEggPower;

    public bool InitialActionSent { get; private set; }

    /// <summary>画面認識のタイムアウトを判定するかどうか。Debugのステップ実行では止めておける。</summary>
    public bool CheckRecognitionTimeout { get; set; } = true;

    public void Reset(GameState startState)
    {
        State = startState;
        InitialActionSent = false;
        _lastRecognized = DateTimeOffset.UtcNow;
    }

    /// <summary>判定結果から、次の状態と送る操作を求める。状態は変えない。</summary>
    public HatchStep Evaluate(VisionResult result, DateTimeOffset now)
    {
        GameState from = State;
        var commands = new List<IControllerCommand>();
        GameState to = from;
        bool transitioned = false;
        bool initialActionSent = InitialActionSent;

        HatchStep Fault(string message) => new(from, GameState.Faulted, Array.Empty<IControllerCommand>(), true, initialActionSent, message);

        void Transition(GameState next)
        {
            to = next;
            transitioned = true;
        }

        if (from is GameState.Stopped or GameState.Completed or GameState.Faulted)
        {
            return new HatchStep(from, from, commands, false, initialActionSent, null);
        }

        if (result.IsShinyCandidate)
        {
            return Fault("色違い候補を検出したため、安全のため自動操作を停止しました。");
        }

        // 最初の「孵化パワー待ち」はボタンを押さずに画面判定だけを行う段階なので、
        // 知らない画面（フィールドなど）が続いてもタイムアウトさせない。
        if (CheckRecognitionTimeout
            && from != GameState.GetEggPower
            && result.Confidence <= 0
            && now - _lastRecognized > _recognitionTimeout)
        {
            return Fault("画面認識がタイムアウトしました。");
        }

        switch (from)
        {
            case GameState.FlyToTown:
                // そらをとぶは HatchStepRunner（孵化ステップ実行画面の「工程ごとの実行」）で行う。
                // この状態遷移（AUTO）では、もう町にいる前提で次へ進む。
                Transition(GameState.GatherParents);
                break;

            case GameState.GatherParents:
                // ボックスでの操作は HatchStepRunner（孵化ステップ実行画面の「工程ごとの実行」）で行う。
                // この状態遷移（AUTO）では、親が手持ちにいる前提で次へ進む。
                Transition(GameState.GetEggPower);
                break;

            case GameState.GetEggPower:
                if (result.HasEggPower)
                {
                    Transition(GameState.StartPicnic);
                }
                break;

            case GameState.StartPicnic:
                if (result.IsPicnicOpen)
                {
                    Transition(GameState.WaitEggGeneration);
                }
                else
                {
                    commands.Add(new PressButtonCommand("OpenPicnic", ControllerButtons.A));
                }
                break;

            case GameState.WaitEggGeneration:
                if (!result.IsPicnicOpen)
                {
                    return Fault("卵生成待機中にピクニック画面を見失いました。");
                }

                if (result.EggCount > 0)
                {
                    Transition(GameState.SetupParty);
                }
                break;

            case GameState.SetupParty:
                if (!initialActionSent)
                {
                    commands.Add(new PressButtonCommand("OpenBox", ControllerButtons.X));
                    initialActionSent = true;
                }
                else
                {
                    Transition(GameState.PrepareHatching);
                }
                break;

            case GameState.PrepareHatching:
                if (result.IsBoxOpen)
                {
                    commands.Add(new PressButtonCommand("CloseBox", ControllerButtons.B));
                    Transition(GameState.Hatching);
                }
                break;

            case GameState.Hatching:
                if (result.IsEggHatched)
                {
                    Transition(GameState.CheckShiny);
                }
                else if (result.Screen == GameScreen.Overworld)
                {
                    commands.Add(new MoveStickCommand(0x00, 0x80, 500));
                }
                break;

            case GameState.CheckShiny:
                if (!result.IsShinyCandidate)
                {
                    commands.Add(new PressButtonCommand("ReleasePokemon", ControllerButtons.B));
                    Transition(GameState.RefillEgg);
                }
                break;

            case GameState.RefillEgg:
                Transition(result.EggCount > 0 ? GameState.Hatching : GameState.GetEggPower);
                break;
        }

        return new HatchStep(from, to, commands, transitioned, initialActionSent, null);
    }

    /// <summary>Evaluate の結果を反映する（操作の送信は呼び出し側で行う）。</summary>
    public void Apply(HatchStep step, VisionResult result, DateTimeOffset now)
    {
        State = step.To;
        InitialActionSent = step.InitialActionSent;
        if (result.Confidence > 0)
        {
            _lastRecognized = now;
        }
    }
}
