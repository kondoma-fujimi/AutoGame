using OpenCvSharp;

namespace AutoGameApprication.Automation;

// 画面判定で使うモデル。WPFやSwitchControllerに依存しないので、
// Tools/VisionCheck（保存画像での判定確認ツール）からも同じファイルを参照する。

public enum GameScreen
{
    Unknown,
    MainMenu,
    Picnic,
    Box,
    Overworld,
    Battle,
    Hatching,
    PokemonSummary,
    Map,
    RestaurantMenu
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
    string? Diagnostic = null,
    int CursorIndex = -1)
{
    public static VisionResult Unknown(DateTimeOffset analyzedAt, string? diagnostic = null) =>
        new(analyzedAt, GameScreen.Unknown, false, false, false, false, false, 0, 0, diagnostic);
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

public interface IVisionAnalyzer
{
    VisionResult Analyze(FramePacket frame, CancellationToken cancellationToken);
}
