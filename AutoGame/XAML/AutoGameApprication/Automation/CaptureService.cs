using System.Collections.Concurrent;
using OpenCvSharp;

namespace AutoGameApprication.Automation;

public interface IFrameSource : IDisposable
{
    bool IsOpened { get; }
    bool TryRead(out Mat? frame);
}

public sealed class OpenCvCaptureSource : IFrameSource
{
    private readonly VideoCapture _capture;

    public OpenCvCaptureSource(int deviceIndex, int width = 1920, int height = 1080)
    {
        _capture = new VideoCapture(deviceIndex, VideoCaptureAPIs.DSHOW);
        if (!_capture.IsOpened())
        {
            _capture.Dispose();
            throw new InvalidOperationException($"キャプチャデバイス番号{deviceIndex}を開けませんでした。");
        }

        _capture.Set(VideoCaptureProperties.FrameWidth, width);
        _capture.Set(VideoCaptureProperties.FrameHeight, height);
    }

    public bool IsOpened => _capture.IsOpened();

    public bool TryRead(out Mat? frame)
    {
        var candidate = new Mat();
        if (!_capture.Read(candidate) || candidate.Empty())
        {
            candidate.Dispose();
            frame = null;
            return false;
        }

        frame = candidate;
        return true;
    }

    public void Dispose()
    {
        _capture.Release();
        _capture.Dispose();
    }
}

public delegate bool LatestFrameCopier(ref long lastFrameNumber, out Mat? frame);

/// <summary>
/// ゲーム画面がすでに読み込んでいる映像を受け取るフレームソース。
/// キャプチャボードを自分では開かないので、自動化を開始・停止してもゲーム画面の接続は切れない。
/// </summary>
public sealed class SharedFrameSource : IFrameSource
{
    private readonly LatestFrameCopier _copyLatestFrame;
    private readonly Func<bool> _isCapturing;
    private long _lastFrameNumber;

    public SharedFrameSource(LatestFrameCopier copyLatestFrame, Func<bool> isCapturing)
    {
        _copyLatestFrame = copyLatestFrame;
        _isCapturing = isCapturing;
    }

    public bool IsOpened => _isCapturing();

    public bool TryRead(out Mat? frame) => _copyLatestFrame(ref _lastFrameNumber, out frame);

    public void Dispose()
    {
        // キャプチャボードの接続はゲーム画面が持っているので、ここでは閉じない。
    }
}

public sealed class CaptureService : IDisposable
{
    private readonly IFrameSource _source;
    private readonly BlockingCollection<FramePacket> _output;
    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _stop = new();
    private Thread? _thread;

    public CaptureService(IFrameSource source, BlockingCollection<FramePacket> output, TimeSpan? interval = null)
    {
        _source = source;
        _output = output;
        _interval = interval ?? TimeSpan.FromMilliseconds(33);
    }

    public void Start()
    {
        if (_thread is not null)
        {
            throw new InvalidOperationException("CaptureServiceは既に開始されています。");
        }

        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "AutoGame-Capture"
        };
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            while (!_stop.IsCancellationRequested && _source.IsOpened)
            {
                if (_output.IsAddingCompleted)
                {
                    // 後段（画面判定）が終了したので、フレームの取得もやめる。
                    break;
                }

                if (_source.TryRead(out Mat? frame) && frame is not null)
                {
                    var packet = new FramePacket(frame, DateTimeOffset.UtcNow);
                    if (!TryAdd(_output, packet))
                    {
                        // キューが満杯（判定が追いついていない）か終了済み。このフレームは使わない。
                        packet.Dispose();
                    }
                }

                _stop.Token.WaitHandle.WaitOne(_interval);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AppLog.Write($"Captureスレッドエラー: {exception.Message}");
        }
        finally
        {
            _output.CompleteAdding();
        }
    }

    private static bool TryAdd(BlockingCollection<FramePacket> output, FramePacket packet)
    {
        try
        {
            return output.TryAdd(packet);
        }
        catch (InvalidOperationException)
        {
            // 後段が CompleteAdding した直後に追加しようとした場合。
            return false;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (_thread is not null && _thread != Thread.CurrentThread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }

        while (_output.TryTake(out FramePacket? packet))
        {
            packet.Dispose();
        }

        _source.Dispose();
        _stop.Dispose();
    }
}
