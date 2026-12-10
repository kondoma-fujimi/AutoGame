using OpenCvSharp;

namespace AutoGameApprication.Automation;

public sealed class SyntheticFrameSource : IFrameSource
{
    private readonly int _width;
    private readonly int _height;

    public SyntheticFrameSource(int width = 1280, int height = 720)
    {
        _width = width;
        _height = height;
    }

    public bool IsOpened => true;

    public bool TryRead(out Mat? frame)
    {
        frame = new Mat(_height, _width, MatType.CV_8UC3, Scalar.Black);
        return true;
    }

    public void Dispose()
    {
    }
}

public sealed class ScriptedVisionAnalyzer : IVisionAnalyzer
{
    private readonly IReadOnlyList<VisionResult> _results;
    private int _index;

    public ScriptedVisionAnalyzer(IEnumerable<VisionResult> results)
    {
        _results = results.ToArray();
        if (_results.Count == 0)
        {
            throw new ArgumentException("認識結果を1件以上指定してください。", nameof(results));
        }
    }

    public VisionResult Analyze(FramePacket frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VisionResult result = _results[Math.Min(_index++, _results.Count - 1)];
        return result with { AnalyzedAt = DateTimeOffset.UtcNow };
    }
}
