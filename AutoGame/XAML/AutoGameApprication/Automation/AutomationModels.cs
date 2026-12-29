namespace AutoGameApprication.Automation;

public enum GameState
{
    // そらをとぶで孵化する町（ベイクタウン）へ移動する（自動孵化の最初の工程）。もう町か近くの道路にいれば飛ばす。
    FlyToTown,
    // 親1・親2をボックスから探して手持ちに加える。
    GatherParents,
    GetEggPower,
    StartPicnic,
    WaitEggGeneration,
    SetupParty,
    PrepareHatching,
    Hatching,
    CheckShiny,
    RefillEgg,
    Stopped,
    Completed,
    Faulted
}

public sealed record GameStateSnapshot(
    GameState State,
    VisionResult Vision,
    DateTimeOffset UpdatedAt,
    string? Error = null);

public static class ControllerButtons
{
    // ビット配置はファームウェア（SwitchDescriptors.h）と Manual 操作に合わせる。
    // 以前は A=1<<0 などになっており、Auto で A を押すと Y が入力されていた。
    public const ushort A = 1 << 2;
    public const ushort B = 1 << 1;
    public const ushort X = 1 << 3;
    public const ushort Y = 1 << 0;
    public const ushort Plus = 1 << 9;
    public const ushort Minus = 1 << 8;
    public const ushort Home = 1 << 12;
    public const ushort Capture = 1 << 13;

    private static readonly (ushort Bit, string Name)[] Names =
    {
        (A, "A"), (B, "B"), (X, "X"), (Y, "Y"), (1 << 4, "L"), (1 << 5, "R"), (1 << 6, "ZL"), (1 << 7, "ZR"),
        (Plus, "+"), (Minus, "-"), (1 << 10, "LS"), (1 << 11, "RS"), (Home, "HOME"), (Capture, "Capture")
    };

    /// <summary>ログや Debug 画面に出すためのボタン名（例: "A", "X+B"）。</summary>
    public static string Describe(ushort buttons)
    {
        string[] names = Names.Where(entry => (buttons & entry.Bit) != 0).Select(entry => entry.Name).ToArray();
        return names.Length == 0 ? $"0x{buttons:X4}" : string.Join("+", names);
    }
}

public interface IControllerCommand
{
    string Name { get; }
    void Execute(SwitchController controller, CancellationToken cancellationToken);
}

public sealed class PressButtonCommand : IControllerCommand
{
    private readonly ushort _button;
    private readonly int _durationMilliseconds;

    public PressButtonCommand(string name, ushort button, int durationMilliseconds = 100)
    {
        Name = name;
        _button = button;
        _durationMilliseconds = durationMilliseconds;
    }

    public string Name { get; }

    public override string ToString() => $"PressButton({ControllerButtons.Describe(_button)}, {_durationMilliseconds}ms) \"{Name}\"";

    public void Execute(SwitchController controller, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        controller.SendAutomaticReport(_button);
        try
        {
            cancellationToken.WaitHandle.WaitOne(_durationMilliseconds);
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            controller.ReleaseAutomaticInputs();
        }
    }
}

public sealed class MoveStickCommand : IControllerCommand
{
    private readonly byte _leftX;
    private readonly byte _leftY;
    private readonly int _durationMilliseconds;

    public MoveStickCommand(byte leftX, byte leftY, int durationMilliseconds)
    {
        _leftX = leftX;
        _leftY = leftY;
        _durationMilliseconds = durationMilliseconds;
    }

    public string Name => "MoveLeftStick";

    public override string ToString() => $"MoveLeftStick(x=0x{_leftX:X2}, y=0x{_leftY:X2}, {_durationMilliseconds}ms)";

    public void Execute(SwitchController controller, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        controller.SendAutomaticReport(0, leftX: _leftX, leftY: _leftY);
        try
        {
            cancellationToken.WaitHandle.WaitOne(_durationMilliseconds);
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            controller.ReleaseAutomaticInputs();
        }
    }
}

public sealed class WaitCommand : IControllerCommand
{
    private readonly int _durationMilliseconds;

    public WaitCommand(int durationMilliseconds) => _durationMilliseconds = durationMilliseconds;

    public string Name => "Wait";

    public override string ToString() => $"Wait({_durationMilliseconds}ms)";

    public void Execute(SwitchController controller, CancellationToken cancellationToken)
    {
        cancellationToken.WaitHandle.WaitOne(_durationMilliseconds);
        cancellationToken.ThrowIfCancellationRequested();
    }
}

public sealed class ReleaseAllCommand : IControllerCommand
{
    public string Name => "ReleaseAll";

    public void Execute(SwitchController controller, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        controller.ReleaseAutomaticInputs();
    }
}

public sealed class SharedGameState
{
    private readonly object _syncRoot = new();
    private GameStateSnapshot _snapshot = new(
        GameState.Stopped,
        VisionResult.Unknown(DateTimeOffset.UtcNow),
        DateTimeOffset.UtcNow);

    public GameStateSnapshot Snapshot
    {
        get
        {
            lock (_syncRoot)
            {
                return _snapshot;
            }
        }
    }

    public void Update(GameState state, VisionResult vision, string? error = null)
    {
        lock (_syncRoot)
        {
            _snapshot = new GameStateSnapshot(state, vision, DateTimeOffset.UtcNow, error);
        }
    }
}
