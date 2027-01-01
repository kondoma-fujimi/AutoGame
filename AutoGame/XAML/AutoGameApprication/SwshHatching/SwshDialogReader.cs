using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace AutoGameApprication.SwshHatching
{
    /// <summary>1 枚の画面から分かった、会話の様子。</summary>
    /// <param name="Text">読めた文字（無ければ空）。</param>
    /// <param name="WindowOpen">画面の下に会話の黒い窓が出ているか。</param>
    public readonly record struct SwshDialog(string Text, bool WindowOpen);

    /// <summary>
    /// 剣盾の画面の下の会話を読む。範囲と色は、剣盾の実機のスクショ（「おや……？」「タマゴが かえって ワンパチが うまれた！」）で測った。
    /// </summary>
    public static class SwshDialogReader
    {
        /// <summary>
        /// 会話の文字を読む範囲（1280x720 の座標）。「うまれた」の文字は下の端が 701 まであるので、
        /// SV 用の範囲（下の端 700）では文字の足が切れる。
        /// </summary>
        public static readonly Rect TextArea = new(230, 580, 760, 135);

        /// <summary>会話の黒い窓の内側。</summary>
        private static readonly Rect WindowArea = new(300, 590, 640, 105);

        // 「おや……？」の窓は 0.99。似た暗さの画面はメニューの 0.71、夜の育て屋の 0.36。
        private const double WindowThreshold = 0.9;

        // 白い文字がこれより少なければ、文字は無い（「おや……？」で 1113、文字の無いフィールドで 0〜10）。
        private const int MinTextPixels = 300;

        public static SwshDialog Read(IMapLabelReader ocr, Mat frame)
        {
            using Mat image = BoxScreenVision.ToBase(frame);
            string text = ReadText(ocr, image, TextArea);
            if (SwshHatchRunner.Classify(text) == SwshDialogKind.None)
            {
                // 「うまれた」の画面は窓が透けて後ろが光るので、白い文字だけを抜き出して読み直す。
                using Mat letters = ExtractWhiteText(image, out int pixels);
                if (pixels >= MinTextPixels)
                {
                    string again = ReadText(ocr, letters, new Rect(0, 0, letters.Width, letters.Height));
                    if (SwshHatchRunner.Classify(again) != SwshDialogKind.None)
                    {
                        text = again;
                    }
                }
            }

            return new SwshDialog(text, IsWindowOpen(image));
        }

        /// <summary>会話の黒い窓（ほぼ一色の暗い灰色）が出ているか。</summary>
        public static bool IsWindowOpen(Mat baseBgr)
        {
            using var region = new Mat(baseBgr, WindowArea);
            using var hsv = new Mat();
            using var dark = new Mat();
            Cv2.CvtColor(region, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(0, 0, 30), new Scalar(180, 60, 75), dark);
            return Cv2.CountNonZero(dark) >= WindowArea.Width * WindowArea.Height * WindowThreshold;
        }

        /// <summary>会話の範囲の白い文字を、白地に黒の画像にする。</summary>
        private static Mat ExtractWhiteText(Mat baseBgr, out int pixels)
        {
            using var region = new Mat(baseBgr, TextArea);
            using var hsv = new Mat();
            using var white = new Mat();
            Cv2.CvtColor(region, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(0, 0, 200), new Scalar(180, 60, 255), white);
            pixels = Cv2.CountNonZero(white);
            using var inverted = new Mat();
            Cv2.BitwiseNot(white, inverted);
            var letters = new Mat();
            Cv2.CvtColor(inverted, letters, ColorConversionCodes.GRAY2BGR);
            return letters;
        }

        private static string ReadText(IMapLabelReader ocr, Mat image, Rect area) =>
            string.Join(" ", ocr.Read(image, area)
                .OrderBy(label => label.Bounds.Y)
                .ThenBy(label => label.Bounds.X)
                .Select(label => label.Text));
    }
}
