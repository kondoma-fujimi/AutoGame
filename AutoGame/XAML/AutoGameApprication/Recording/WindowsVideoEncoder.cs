using System.Buffers;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;

namespace AutoGameApprication.Recording
{
    /// <summary>
    /// Windows に入っている機能（Media Foundation）で H.264 の mp4 を書き出す。追加のソフトは要らない。
    /// GPU は使わない。HardwareAccelerationEnabled を true にすると、実機の PC（RTX 2070）では必ず 0xC00D6D60 で失敗するため。
    /// </summary>
    public sealed class WindowsVideoEncoder : IVideoEncoder
    {
        /// <summary>書き込みを待たせておける枚数（1080p で 1 枚約 3MB）。</summary>
        private const int QueueLength = 15;

        private static readonly TimeSpan FinishTimeout = TimeSpan.FromSeconds(60);

        private sealed record Frame(byte[] Buffer, TimeSpan Timestamp, TimeSpan Duration);

        private readonly VideoFormat _format;
        private readonly CancellationTokenSource _cancel = new();
        private readonly Channel<Frame> _frames = Channel.CreateBounded<Frame>(
            new BoundedChannelOptions(QueueLength) { SingleWriter = true });
        private readonly Task _encoding;

        public WindowsVideoEncoder(string path, VideoFormat format)
        {
            _format = format;
            _encoding = Task.Run(() => EncodeAsync(path));
        }

        public bool TryWrite(ReadOnlySpan<byte> nv12, TimeSpan timestamp, TimeSpan duration)
        {
            if (_encoding.IsCompleted)
            {
                _encoding.GetAwaiter().GetResult();
                throw new IOException("動画の書き込みが途中で終わりました。");
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(_format.Nv12Length);
            nv12.CopyTo(buffer);
            if (_frames.Writer.TryWrite(new Frame(buffer, timestamp, duration)))
            {
                return true;
            }

            ArrayPool<byte>.Shared.Return(buffer);
            return false;
        }

        public void Finish()
        {
            _frames.Writer.TryComplete();
            if (!_encoding.Wait(FinishTimeout))
            {
                _cancel.Cancel();
                throw new TimeoutException("動画ファイルを閉じられませんでした。");
            }
        }

        public void Dispose()
        {
            _frames.Writer.TryComplete();
            if (!_encoding.IsCompleted)
            {
                _cancel.Cancel();
            }
        }

        private async Task EncodeAsync(string path)
        {
            VideoEncodingProperties input = VideoEncodingProperties.CreateUncompressed(
                MediaEncodingSubtypes.Nv12, (uint)_format.Width, (uint)_format.Height);
            input.FrameRate.Numerator = (uint)_format.FramesPerSecond;
            input.FrameRate.Denominator = 1;

            var source = new MediaStreamSource(new VideoStreamDescriptor(input))
            {
                BufferTime = TimeSpan.Zero,
                CanSeek = false
            };
            source.Starting += (_, e) => e.Request.SetActualStartPosition(TimeSpan.Zero);
            source.SampleRequested += OnSampleRequested;

            VideoEncodingProperties video = VideoEncodingProperties.CreateH264();
            video.Width = (uint)_format.Width;
            video.Height = (uint)_format.Height;
            video.Bitrate = _format.Bitrate;
            video.FrameRate.Numerator = (uint)_format.FramesPerSecond;
            video.FrameRate.Denominator = 1;
            video.PixelAspectRatio.Numerator = 1;
            video.PixelAspectRatio.Denominator = 1;
            var profile = new MediaEncodingProfile
            {
                Container = new ContainerEncodingProperties { Subtype = MediaEncodingSubtypes.Mpeg4 },
                Video = video,
                Audio = null
            };

            await using var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            using var output = file.AsRandomAccessStream();
            var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = false };
            PrepareTranscodeResult prepared = await transcoder
                .PrepareMediaStreamSourceTranscodeAsync(source, output, profile)
                .AsTask(_cancel.Token).ConfigureAwait(false);
            if (!prepared.CanTranscode)
            {
                throw new IOException($"この PC では動画を書き出せません（{prepared.FailureReason}）。");
            }

            await prepared.TranscodeAsync().AsTask(_cancel.Token).ConfigureAwait(false);
        }

        /// <summary>次の 1 枚を渡す。まだ無ければ届くまで待ち、録画が終わっていれば null（終わり）を渡す。</summary>
        private async void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
        {
            MediaStreamSourceSampleRequest request = args.Request;
            MediaStreamSourceSampleRequestDeferral deferral = request.GetDeferral();
            try
            {
                if (await _frames.Reader.WaitToReadAsync(_cancel.Token).ConfigureAwait(false) &&
                    _frames.Reader.TryRead(out Frame? frame))
                {
                    MediaStreamSample sample = MediaStreamSample.CreateFromBuffer(
                        frame.Buffer.AsBuffer(0, _format.Nv12Length), frame.Timestamp);
                    sample.Duration = frame.Duration;
                    sample.KeyFrame = true;
                    sample.Processed += (_, _) => ArrayPool<byte>.Shared.Return(frame.Buffer);
                    request.Sample = sample;
                }
                else
                {
                    request.Sample = null;
                }
            }
            catch (Exception)
            {
                // ここから例外を出すとアプリごと落ちるので、映像の終わりとして扱う。
                request.Sample = null;
            }
            finally
            {
                deferral.Complete();
            }
        }
    }
}
