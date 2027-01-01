using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>フィールドの画面かどうかと、枠の中と外の色を調べる。位置は 1280×720 での値。</summary>
    public static class FieldScreen
    {
        /// <summary>会話などのメッセージの窓が出ているか。窓の左上の黄色い角と、下のふちの暗い帯で見分ける。画面は 1280x720。</summary>
        public static bool IsMessage(Mat screen)
        {
            using var corner = new Mat(screen, new Rect(324, 521, 18, 4));
            using var band = new Mat(screen, new Rect(360, 622, 500, 14));
            Scalar yellow = Cv2.Mean(corner);
            Cv2.MeanStdDev(band, out Scalar dark, out Scalar spread);
            return yellow.Val0 < 100 && yellow.Val1 > 150 && yellow.Val2 > 180
                && dark.Val0 < 75 && dark.Val1 < 65 && dark.Val2 < 55 && Math.Max(spread.Val0, Math.Max(spread.Val1, spread.Val2)) < 10;
        }

        private const int MapX = 1160, MapY = 600, MapRadius = 100;

        /// <summary>ミニマップの真ん中にある黄色い丸の、ふだんの赤の明るさ。</summary>
        private const double MarkerRed = 229;

        /// <summary>
        /// 右下のミニマップが出ていて、自由に歩ける画面か。見られる画面なら、暗くなっている分の明るさを戻す（frame を書き換える）。
        /// メニュー・戦闘・ピクニック・画面の切り替わりではミニマップが出ないので、そこでの見まちがいを除ける。
        /// </summary>
        public static bool Prepare(Mat frame)
        {
            (double blue, double green, double red) = ColorAt(frame, 0);
            if (IsMarker(blue, green, red))
            {
                return !IsWideYellow(frame);
            }

            // Switch は約 5 分操作が無いと、画面全体を約 0.3 倍に暗くする（焼き付き防止）。その時は丸も同じ割合で暗い。
            if (red is < 60 or > 80 || green < red * 0.7 || green > red * 0.95 || blue > red * 0.4)
            {
                return false;
            }

            frame.ConvertTo(frame, -1, MarkerRed / red);
            return true;
        }

        /// <summary>
        /// 明るいままのフィールドの画面か。ボタンを押し続けている間は画面が暗くならないので、暗い場面をフィールドとまちがえないこちらを使う。
        /// </summary>
        public static bool IsBrightField(Mat frame)
        {
            (double blue, double green, double red) = ColorAt(frame, 0);
            return IsMarker(blue, green, red) && !IsWideYellow(frame);
        }

        /// <summary>
        /// 真ん中の丸が明るく見えているか。黄色い砂地の上では IsBrightField が false になるので、「N」も読めている時はこちらを使う。
        /// </summary>
        public static bool HasBrightMarker(Mat frame)
        {
            (double blue, double green, double red) = ColorAt(frame, 0);
            return IsMarker(blue, green, red);
        }

        /// <summary>丸の青は 15〜40。昼の枯れ草（青 85〜110）をまちがえないように、60 で分ける。</summary>
        private static bool IsMarker(double blue, double green, double red) => red > 200 && green > 150 && blue < 60;

        /// <summary>戦闘の「バッグ」を選んでいる時の黄色い行が、ちょうど丸の所に重なる。丸は小さいので、左右も黄色ければ丸ではない。</summary>
        private static bool IsWideYellow(Mat frame) => new[] { -20, 20 }.All(offset =>
        {
            (double blue, double green, double red) = ColorAt(frame, offset);
            return IsMarker(blue, green, red);
        });

        /// <summary>ミニマップの真ん中（自分の場所の黄色い丸がある）から、横に offset ずれた所の色。</summary>
        private static (double Blue, double Green, double Red) ColorAt(Mat frame, int offset)
        {
            int x = (MapX + offset) * frame.Width / 1280, y = MapY * frame.Height / 720;
            using Mat center = new Mat(frame, new Rect(x - 2, y - 2, 5, 5) & new Rect(0, 0, frame.Width, frame.Height));
            Scalar color = Cv2.Mean(center);
            return (color.Val0, color.Val1, color.Val2);
        }

        /// <summary>枠の中で、指定した色の部分の割合。ほとんど隠れている時は、色では判断しないので 0。</summary>
        public static double ColorRatio(Mat frame, Rect box, FieldColor color) =>
            Ratio(frame, box, null, color, box.Width * box.Height * 0.2) ?? 0;

        /// <summary>画面の左端を 0、右端を 1 とした、枠の真ん中の場所。</summary>
        public static double Position(Rect box, int width) => (box.X + box.Width / 2.0) / width;

        /// <summary>枠のすぐ外側で、指定した色の部分の割合。外側がほとんど見えない時は、断らないように 1。</summary>
        public static double AroundRatio(Mat frame, Rect box, FieldColor color)
        {
            int marginX = Math.Max(8, box.Width / 4), marginY = Math.Max(8, box.Height / 2);
            Rect outer = new Rect(box.X - marginX, box.Y - marginY, box.Width + 2 * marginX, box.Height + 2 * marginY)
                & new Rect(0, 0, frame.Width, frame.Height);
            return Ratio(frame, outer, box, color, 10) ?? 1;
        }

        /// <summary>area の中（exclude とミニマップに重なる所は除く）で、色の範囲に入る割合。見える所が minimum より少なければ null。</summary>
        private static double? Ratio(Mat frame, Rect area, Rect? exclude, FieldColor color, double minimum)
        {
            using Mat part = new Mat(frame, area);
            using var hsv = new Mat();
            Cv2.CvtColor(part, hsv, ColorConversionCodes.BGR2HSV);
            using var match = new Mat();
            if (color.HueMin <= color.HueMax)
            {
                Cv2.InRange(hsv, new Scalar(color.HueMin, color.SaturationMin, color.ValueMin), new Scalar(color.HueMax, 255, color.ValueMax), match);
            }
            else
            {
                using var low = new Mat();
                Cv2.InRange(hsv, new Scalar(0, color.SaturationMin, color.ValueMin), new Scalar(color.HueMax, 255, color.ValueMax), low);
                Cv2.InRange(hsv, new Scalar(color.HueMin, color.SaturationMin, color.ValueMin), new Scalar(179, 255, color.ValueMax), match);
                Cv2.BitwiseOr(match, low, match);
            }

            using var visible = new Mat(part.Size(), MatType.CV_8UC1, Scalar.All(255));
            double scale = frame.Width / 1280.0;
            Cv2.Circle(visible, new Point((int)(MapX * scale) - area.X, (int)(MapY * scale) - area.Y), (int)(MapRadius * scale), Scalar.All(0), -1);
            if (exclude is { } inner)
            {
                Cv2.Rectangle(visible, new Rect(inner.X - area.X, inner.Y - area.Y, inner.Width, inner.Height), Scalar.All(0), -1);
            }

            int total = Cv2.CountNonZero(visible);
            if (total == 0 || total < minimum)
            {
                return null;
            }

            Cv2.BitwiseAnd(match, visible, match);
            return (double)Cv2.CountNonZero(match) / total;
        }

        public static void Draw(Mat frame, IEnumerable<FieldDetection> detections)
        {
            foreach (FieldDetection detection in detections)
            {
                Scalar color = detection.LooksShiny ? new Scalar(0, 0, 255) : new Scalar(0, 255, 255);
                Cv2.Rectangle(frame, detection.Box, color, Math.Max(2, frame.Width / 500));
            }
        }
    }
}
