using OpenCvSharp;

namespace AutoGameApprication.Automation;

public enum GameScreen
{
    Unknown,
    MainMenu,
    Picnic,
    Box,
    Overworld,
    Battle,
    Hatching,
    PokemonSummary
}

public enum GameState
{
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

public sealed class FramePacket : IDisposable
{
    public FramePacket(Mat frame, DateTimeOffset capturedAt)
    {
        Frame = frame ?? throw new ArgumentNullException(nameof(frame));
        CapturedAt = capturedAt;
    }

    public Mat Frame { get; }
    public DateTimeOffset CapturedAt { get; }

    public void Dispose() => Frame.Dispose();
}

public sealed record VisionResult(
    DateTimeOffset AnalyzedAt,
    GameScreen Screen,
    bool IsPicnicOpen,
    bool IsBoxOpen,
    bool HasEggPower,
    bool IsEggHatched,
    bool IsShinyCandidate,
    int EggCount,
    double Confidence,
    string? Diagnostic = null)
{
    public static VisionResult Unknown(DateTimeOffset analyzedAt, string? diagnostic = null) =>
        new(analyzedAt, GameScreen.Unknown, false, false, false, false, false, 0, 0, diagnostic);
}

public sealed record GameStateSnapshot(
    GameState State,
    VisionResult Vision,
    DateTimeOffset UpdatedAt,
    string? Error = null);

public static class ControllerButtons
{
    public const ushort A = 1 << 0;
    public const ushort B = 1 << 1;
    public const ushort X = 1 << 2;
    public const ushort Y = 1 << 3;
    public const ushort Plus = 1 << 4;
    public const ushort Minus = 1 << 5;
    public const ushort Home = 1 << 6;
    public const ushort Capture = 1 << 7;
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
