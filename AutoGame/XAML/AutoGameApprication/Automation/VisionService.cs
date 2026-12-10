using System.Collections.Concurrent;
using OpenCvSharp;

namespace AutoGameApprication.Automation;

public interface IVisionAnalyzer
{
    VisionResult Analyze(FramePacket frame, CancellationToken cancellationToken);
}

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
    private Thread? _thread;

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
                    VisionResult result = _analyzer.Analyze(frame, _stop.Token);
                    AppLog.Write($"Vision結果: screen={result.Screen}, confidence={result.Confidence:F2}, eggs={result.EggCount}, {result.Diagnostic}");
                    if (!_output.TryAdd(result))
                    {
                        AppLog.Write("Vision結果キューが終了しているため、認識結果を破棄しました。");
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
        }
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
