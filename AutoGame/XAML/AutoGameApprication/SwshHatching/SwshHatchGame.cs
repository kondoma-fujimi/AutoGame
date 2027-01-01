using System.Diagnostics;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace AutoGameApprication.SwshHatching
{
    /// <summary>本物のゲームにつなぐ係。操作は Pico、文字はキャプチャ映像を Windows の文字認識で読む。</summary>
    public sealed class SwshHatchGame : ISwshHatchGame
    {
        /// <summary>会話の文字を読む範囲（1280x720 の座標）。画面の下の会話の窓のあたり。</summary>
        public static readonly Rect DialogArea = new(150, 530, 980, 170);

        private const int PressMilliseconds = 100;

        private readonly SwitchController _controller;
        private readonly LatestFrameCopier _copyLatestFrame;
        private readonly IMapLabelReader _ocr;
        private readonly Action<string>? _onText;
        private readonly Stopwatch _sinceFrame = Stopwatch.StartNew();
        private long _lastFrameNumber;
        private Task<string>? _reading;

        /// <param name="onText">文字を読むたびに呼ばれる（画面に出す用）。</param>
        public SwshHatchGame(SwitchController controller, LatestFrameCopier copyLatestFrame, IMapLabelReader ocr, Action<string>? onText = null)
        {
            _controller = controller;
            _copyLatestFrame = copyLatestFrame;
            _ocr = ocr;
            _onText = onText;
        }

        public void TiltStick(byte x, byte y) => _controller.SendAutomaticReport(0, leftX: x, leftY: y);

        public void Release() => _controller.ReleaseAutomaticInputs();

        public void PressB(CancellationToken cancellationToken)
        {
            _controller.SendAutomaticReport(SwitchButton.B.ToMask());
            try
            {
                cancellationToken.WaitHandle.WaitOne(PressMilliseconds);
            }
            finally
            {
                _controller.ReleaseAutomaticInputs();
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// 文字を読むのは少し時間がかかるので、別のスレッドで読ませておき、終わっていれば結果を返して次を読み始める。
        /// </summary>
        public string? TryReadDialog()
        {
            if (_reading is { IsCompleted: false })
            {
                return null;
            }

            string? text = _reading?.GetAwaiter().GetResult();
            _reading = null;
            if (_copyLatestFrame(ref _lastFrameNumber, out Mat? frame) && frame is not null)
            {
                _sinceFrame.Restart();
                _reading = Task.Run(() =>
                {
                    using (frame)
                    {
                        return ReadDialog(_ocr, frame);
                    }
                });
            }
            else if (_sinceFrame.Elapsed > TimeSpan.FromSeconds(5))
            {
                throw new SwshHatchException("映像が届きません。キャプチャボードの接続を確認してください。");
            }

            if (text is not null)
            {
                _onText?.Invoke(text);
            }

            return text;
        }

        /// <summary>1 枚の画像から、会話の欄の文字を読む。</summary>
        public static string ReadDialog(IMapLabelReader ocr, Mat frame)
        {
            using Mat image = BoxScreenVision.ToBase(frame);
            return string.Join(" ", ocr.Read(image, DialogArea)
                .OrderBy(label => label.Bounds.Y)
                .ThenBy(label => label.Bounds.X)
                .Select(label => label.Text));
        }
    }
}
