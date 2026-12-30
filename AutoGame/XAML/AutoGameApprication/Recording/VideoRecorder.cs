using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using AutoGameApprication.Automation;
using OpenCvSharp;

namespace AutoGameApprication.Recording
{
    /// <summary>
    /// 渡された画像（AppScreenComposer がまとめたアプリの画面など）を動画ファイル（mp4）に録画する。音は入らない。
    /// 一定間隔で最新の画像を受け取る。
    /// 録画に失敗しても例外は外へ出さず、ログに書いて録画だけをやめる（孵化などは止めない）。
    /// </summary>
    public sealed class VideoRecorder : IVideoClip
    {
        public const int FramesPerSecond = 30;
        private const int MaxWidth = 1920;
        private const int MaxHeight = 1080;

        /// <summary>空き容量がこれより少なければ録画を始めない。</summary>
        private const long MinimumFreeBytesToStart = 5L * 1024 * 1024 * 1024;

        /// <summary>録画中に空き容量がこれより少なくなったら録画をやめる。</summary>
        private const long MinimumFreeBytes = 2L * 1024 * 1024 * 1024;

        private static readonly ConcurrentDictionary<VideoRecorder, byte> Active = new();

        // BGR → YUV（BT.709、16〜235）。HD の動画はこの変換で再生される。
        private static readonly float[,] LumaMatrix = { { 0.0620f, 0.6142f, 0.1826f, 16f } };
        private static readonly float[,] ChromaMatrix =
        {
            { 0.4392f, -0.3386f, -0.1006f, 128f },
            { -0.0403f, -0.3989f, 0.4392f, 128f }
        };

        private readonly LatestFrameCopier _copyLatestFrame;
        private readonly Func<string, VideoFormat, IVideoEncoder> _createEncoder;
        private readonly ManualResetEventSlim _stop = new();
        private readonly TaskCompletionSource<bool> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _stopAt = long.MaxValue;

        private VideoRecorder(string path, LatestFrameCopier copyLatestFrame, Func<string, VideoFormat, IVideoEncoder> createEncoder)
        {
            FilePath = path;
            _copyLatestFrame = copyLatestFrame;
            _createEncoder = createEncoder;
        }

        public string FilePath { get; }

        /// <summary>録画中の動画が 1 本でもあるか。</summary>
        public static bool IsAnyActive => !Active.IsEmpty;

        /// <summary>録画に失敗した時に、理由を知らせる（録画のスレッドから呼ぶ）。始めてすぐの失敗も、その時に届く。</summary>
        public static event Action<VideoRecorder, string>? Failed;

        /// <summary>録画を始める。ファイルへの書き込みは別スレッドで行うので、すぐに戻る。</summary>
        public static VideoRecorder Start(
            string path,
            LatestFrameCopier copyLatestFrame,
            Func<string, VideoFormat, IVideoEncoder>? createEncoder = null)
        {
            var recorder = new VideoRecorder(path, copyLatestFrame, createEncoder ?? ((file, format) => new WindowsVideoEncoder(file, format)));
            Active[recorder] = 0;
            new Thread(recorder.Run) { IsBackground = true, Name = "VideoRecorder" }.Start();
            return recorder;
        }

        /// <summary>録画を終える。再生できるファイルができたら true、何も残せなかったら false。</summary>
        /// <param name="tail">終わりと言われてから録り続ける時間。</param>
        public Task<bool> StopAsync(TimeSpan tail = default)
        {
            if (tail > TimeSpan.Zero)
            {
                Interlocked.CompareExchange(ref _stopAt, Stopwatch.GetTimestamp() + (long)(tail.TotalSeconds * Stopwatch.Frequency), long.MaxValue);
            }
            else
            {
                _stop.Set();
            }

            return _finished.Task;
        }

        /// <summary>アプリを閉じる時に、録画中の動画を全部終わらせる（途中で閉じると再生できないファイルになるため）。</summary>
        public static void StopAll(TimeSpan timeout)
        {
            Task[] tasks = Active.Keys.Select(recorder => (Task)recorder.StopAsync()).ToArray();
            Task.WaitAll(tasks, timeout);
        }

        private void Run()
        {
            bool saved = false;
            string? reason = null;
            try
            {
                saved = Record();
            }
            catch (Exception exception)
            {
                reason = Describe(exception.GetBaseException());
                AppLog.Write($"録画できませんでした（{Path.GetFileName(FilePath)}）: {reason}");
            }
            finally
            {
                if (!saved)
                {
                    TryDelete(FilePath);
                }

                Active.TryRemove(this, out _);
                _finished.TrySetResult(saved);
            }

            if (reason is not null)
            {
                Failed?.Invoke(this, reason);
            }
        }

        /// <summary>Windows の機能の例外はメッセージが空のことがあるので、番号（HRESULT）も付ける。</summary>
        private static string Describe(Exception exception)
        {
            string message = exception.Message.Trim();
            return $"{(message.Length > 0 ? message : exception.GetType().Name)}（0x{exception.HResult:X8}）";
        }

        private bool ShouldStop => _stop.IsSet || Stopwatch.GetTimestamp() >= Interlocked.Read(ref _stopAt);

        private bool Record()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            if (FreeBytes(FilePath) < MinimumFreeBytesToStart)
            {
                throw new IOException("保存先の空き容量が 5GB より少ないので、録画しません。");
            }

            long frameNumber = -1;
            Mat? first;
            while (!_copyLatestFrame(ref frameNumber, out first) || first is null)
            {
                if (ShouldStop)
                {
                    return false;
                }

                _stop.Wait(15);
            }

            VideoFormat format = FormatFor(first.Width, first.Height);
            byte[] nv12 = new byte[format.Nv12Length];
            using (first)
            {
                ConvertToNv12(first, format, nv12);
            }

            using IVideoEncoder encoder = _createEncoder(FilePath, format);
            TimeSpan duration = TimeSpan.FromSeconds(1.0 / FramesPerSecond);
            var clock = Stopwatch.StartNew();
            long written = 0;
            long dropped = 0;
            for (long index = 0; !ShouldStop; index++)
            {
                double wait = index * 1000.0 / FramesPerSecond - clock.Elapsed.TotalMilliseconds;
                if (wait >= 1)
                {
                    _stop.Wait((int)wait);
                }
                else if (wait < -1000)
                {
                    // 1 秒以上遅れたら、追いつこうとせずに今の時刻へ進める。
                    index = (long)(clock.Elapsed.TotalSeconds * FramesPerSecond);
                }

                if (_copyLatestFrame(ref frameNumber, out Mat? frame) && frame is not null)
                {
                    using (frame)
                    {
                        ConvertToNv12(frame, format, nv12);
                    }
                }

                // 新しい画像が無ければ、同じ画像をもう一度入れて間隔をそろえる。
                if (encoder.TryWrite(nv12, TimeSpan.FromSeconds((double)index / FramesPerSecond), duration))
                {
                    written++;
                }
                else
                {
                    dropped++;
                }

                if (index % (FramesPerSecond * 10) == 0 && FreeBytes(FilePath) < MinimumFreeBytes)
                {
                    AppLog.Write("保存先の空き容量が 2GB より少なくなったので、録画をやめます。");
                    break;
                }
            }

            encoder.Finish();
            string droppedText = dropped > 0 ? $"、書き込みが間に合わず抜けた画像 {dropped} 枚" : string.Empty;
            AppLog.Write($"録画を終えました（{clock.Elapsed:hh\\:mm\\:ss}、{new FileInfo(FilePath).Length / 1024.0 / 1024.0:0} MB{droppedText}）。");
            return written > 0;
        }

        /// <summary>1920x1080 に収まる大きさ（縦横比はそのまま、幅と高さは偶数）。</summary>
        private static VideoFormat FormatFor(int width, int height)
        {
            double scale = Math.Min(1.0, Math.Min((double)MaxWidth / width, (double)MaxHeight / height));
            return new VideoFormat((int)(width * scale) / 2 * 2, (int)(height * scale) / 2 * 2, FramesPerSecond);
        }

        private static void ConvertToNv12(Mat bgr, VideoFormat format, byte[] nv12)
        {
            var size = new Size(format.Width, format.Height);
            using Mat? resized = bgr.Size() == size ? null : new Mat();
            if (resized is not null)
            {
                Cv2.Resize(bgr, resized, size, interpolation: InterpolationFlags.Area);
            }

            Mat full = resized ?? bgr;
            using var half = new Mat();
            Cv2.Resize(full, half, new Size(format.Width / 2, format.Height / 2), interpolation: InterpolationFlags.Area);

            GCHandle handle = GCHandle.Alloc(nv12, GCHandleType.Pinned);
            try
            {
                IntPtr address = handle.AddrOfPinnedObject();
                using Mat luma = Mat.FromPixelData(format.Height, format.Width, MatType.CV_8UC1, address);
                using Mat chroma = Mat.FromPixelData(format.Height / 2, format.Width / 2, MatType.CV_8UC2, address + format.Width * format.Height);
                using Mat lumaMatrix = Mat.FromArray(LumaMatrix);
                using Mat chromaMatrix = Mat.FromArray(ChromaMatrix);
                Cv2.Transform(full, luma, lumaMatrix);
                Cv2.Transform(half, chroma, chromaMatrix);
            }
            finally
            {
                handle.Free();
            }
        }

        private static long FreeBytes(string path)
        {
            try
            {
                return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
            {
                // ネットワークの場所などで調べられなければ、足りているものとして続ける。
                return long.MaxValue;
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"録画の途中のファイルを消せませんでした（{Path.GetFileName(path)}）: {exception.Message}");
            }
        }
    }
}
