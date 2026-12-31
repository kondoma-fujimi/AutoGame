using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>フィールドの画面かどうかと、枠の中の色を調べる。位置は 1280×720 での値。</summary>
    public static class FieldScreen
    {
        private const int MapX = 1160, MapY = 600, MapRadius = 100;

        /// <summary>
        /// 右下のミニマップが出ていて、自由に歩ける画面か。
        /// メニュー・戦闘・ピクニック・画面の切り替わりでは出ないので、そこでの見まちがいを除ける。
        /// </summary>
        public static bool HasMiniMap(Mat frame)
        {
            // ミニマップの真ん中にある、自分の場所の黄色い丸
            int x = MapX * frame.Width / 1280, y = MapY * frame.Height / 720;
            using Mat center = new Mat(frame, new Rect(x - 2, y - 2, 5, 5) & new Rect(0, 0, frame.Width, frame.Height));
            Scalar color = Cv2.Mean(center);
            return color.Val2 > 200 && color.Val1 > 150 && color.Val0 < 120;
        }

        /// <summary>枠の中で、指定した色の部分の割合（ミニマップに重なる所は数えない）。</summary>
        public static double ColorRatio(Mat frame, Rect box, ShinyColor color)
        {
            using Mat part = new Mat(frame, box);
            using var hsv = new Mat();
            Cv2.CvtColor(part, hsv, ColorConversionCodes.BGR2HSV);
            using var match = new Mat();
            Cv2.InRange(hsv, new Scalar(color.HueMin, color.SaturationMin, color.ValueMin), new Scalar(color.HueMax, 255, 255), match);
            using var visible = new Mat(part.Size(), MatType.CV_8UC1, Scalar.All(255));
            double scale = frame.Width / 1280.0;
            Cv2.Circle(visible, new Point((int)(MapX * scale) - box.X, (int)(MapY * scale) - box.Y), (int)(MapRadius * scale), Scalar.All(0), -1);
            int total = Cv2.CountNonZero(visible);
            // ほとんど隠れている時は、色では判断しない。
            if (total < box.Width * box.Height * 0.2)
            {
                return 0;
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
