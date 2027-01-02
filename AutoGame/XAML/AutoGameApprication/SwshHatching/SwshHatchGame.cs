using System.Diagnostics;
using AutoGameApprication.Automation;
using AutoGameApprication.Controller;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace AutoGameApprication.SwshHatching
{
    /// <summary>本物のゲームにつなぐ係。操作は Pico、文字はキャプチャ映像を Windows の文字認識で読む。</summary>
    public sealed class SwshHatchGame : ISwshHatchGame
    {
        private const int PressMilliseconds = 100;

        private readonly SwitchController _controller;
        private readonly LatestFrameCopier _copyLatestFrame;
        private readonly IMapLabelReader _ocr;
        private readonly Action<SwshDialog>? _onText;
        private readonly Stopwatch _sinceFrame = Stopwatch.StartNew();
        private long _lastFrameNumber;
        private Task<SwshDialog>? _reading;

        /// <param name="onText">文字を読むたびに呼ばれる（画面に出す用）。</param>
        public SwshHatchGame(SwitchController controller, LatestFrameCopier copyLatestFrame, IMapLabelReader ocr, Action<SwshDialog>? onText = null)
        {
            _controller = controller;
            _copyLatestFrame = copyLatestFrame;
            _ocr = ocr;
            _onText = onText;
        }

        public void TiltStick(byte x, byte y, bool dash = false) =>
            _controller.SendAutomaticReport(dash ? SwitchButton.B.ToMask() : (ushort)0, leftX: x, leftY: y);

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
        public SwshDialog? TryReadDialog()
        {
            if (_reading is { IsCompleted: false })
            {
                return null;
            }

            SwshDialog? dialog = _reading?.GetAwaiter().GetResult();
            _reading = null;
            if (_copyLatestFrame(ref _lastFrameNumber, out Mat? frame) && frame is not null)
            {
                _sinceFrame.Restart();
                _reading = Task.Run(() =>
                {
                    using (frame)
                    {
                        return SwshDialogReader.Read(_ocr, frame);
                    }
                });
            }
            else if (_sinceFrame.Elapsed > TimeSpan.FromSeconds(5))
            {
                throw new SwshHatchException("映像が届きません。キャプチャボードの接続を確認してください。");
            }

            if (dialog is { } read)
            {
                _onText?.Invoke(read);
            }

            return dialog;
        }
    }
}
