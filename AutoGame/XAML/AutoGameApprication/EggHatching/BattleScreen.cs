using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    /// <summary>戦闘のコマンドが出ている時の、相手と自分の様子。</summary>
    public sealed record BattleState(double EnemyHp, bool EnemyAsleep, double OwnHp);

    /// <summary>戦闘の画面（1280x720）から、HP と眠りの印を読む。</summary>
    public static class BattleScreen
    {
        /// <summary>相手の名前と HP は、カメラに合わせて画面の上の方を左右に動く。</summary>
        private static readonly Rect EnemyPanelArea = new(0, 50, 1280, 150);

        private static readonly Rect WholePanelArea = new(0, 50, 1280, 590);

        private const int BarLength = 134;
        private const int LineLength = 120;
        private const int BarHeight = 20;

        /// <summary>自分の HP のバー（数字と重ならない、いちばん下の細い所）。</summary>
        private static readonly Rect OwnBar = new(68, 651, 185, 3);

        /// <summary>相手の HP のバーが見つからなければ null。</summary>
        public static BattleState? Read(Mat frame)
        {
            if (FindEnemyBar(frame, EnemyPanelArea) is not { } bar)
            {
                return null;
            }

            double enemy = Filled(frame, new Rect(bar.X - 1, bar.Y + BarHeight / 2, Math.Min(BarLength - 4, frame.Width - bar.X), 3));
            return new BattleState(enemy, HasSleepMark(frame, bar), Filled(frame, OwnBar));
        }

        /// <summary>バーの上下の白い線（長さ 120 以上、間かく 20）を探す。</summary>
        private static Point? FindEnemyBar(Mat frame, Rect panel)
        {
            using var area = new Mat(frame, panel);
            using var gray = new Mat();
            using var lines = new Mat();
            using var column = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(1, 7));
            Cv2.CvtColor(area, gray, ColorConversionCodes.BGR2GRAY);
            Cv2.MorphologyEx(gray, lines, MorphTypes.TopHat, column);
            Cv2.Threshold(lines, lines, 10, 1, ThresholdTypes.Binary);
            using var sum = new Mat();
            using var asFloat = new Mat();
            lines.ConvertTo(asFloat, MatType.CV_32F);
            Cv2.BoxFilter(asFloat, sum, -1, new Size(LineLength, 1), new Point(0, 0), true, BorderTypes.Constant);
            using var upper = new Mat(sum, new Rect(0, 0, sum.Width, sum.Height - BarHeight - 1));
            using var upperNext = new Mat(sum, new Rect(0, 1, sum.Width, sum.Height - BarHeight - 1));
            using var lower = new Mat(sum, new Rect(0, BarHeight, sum.Width, sum.Height - BarHeight - 1));
            using var lowerNext = new Mat(sum, new Rect(0, BarHeight + 1, sum.Width, sum.Height - BarHeight - 1));
            using var top = new Mat();
            using var bottom = new Mat();
            using var both = new Mat();
            Cv2.Max(upper, upperNext, top);
            Cv2.Max(lower, lowerNext, bottom);
            Cv2.Min(top, bottom, both);
            Cv2.MinMaxLoc(both, out _, out double best, out _, out Point at);
            return best >= 0.9 ? new Point(at.X + panel.X, at.Y + panel.Y) : null;
        }

        /// <summary>
        /// 相手の名前が出ている所（HP のバーのすぐ上）。見つからなければ null。
        /// 相手が低い所にいると、バーは画面の下の方にも出るので、自分の HP より上の全部を探す。
        /// </summary>
        public static Rect? FindEnemyName(Mat frame)
        {
            if (FindEnemyBar(frame, WholePanelArea) is not { } bar)
            {
                return null;
            }

            Rect name = new Rect(bar.X - 8, bar.Y - 38, BarLength + 24, 36) & new Rect(0, 0, frame.Width, frame.Height);
            return name.Width > 100 && name.Height > 30 ? name : null;
        }

        /// <summary>緑・オレンジ・赤で塗られている割合。</summary>
        private static double Filled(Mat frame, Rect area)
        {
            using var bar = new Mat(frame, area);
            using var hsv = new Mat();
            using var vivid = new Mat();
            using var columns = new Mat();
            Cv2.CvtColor(bar, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(0, 150, 150), new Scalar(180, 255, 255), vivid);
            Cv2.Reduce(vivid, columns, ReduceDimension.Row, ReduceTypes.Avg, MatType.CV_32F);
            using Mat full = columns.GreaterThan(150);
            return Cv2.CountNonZero(full) / (double)area.Width;
        }

        /// <summary>バーの右の、水色の「ZZ」の印。</summary>
        private static bool HasSleepMark(Mat frame, Point bar)
        {
            Rect place = new Rect(bar.X + 138, bar.Y - 6, 40, 34) & new Rect(0, 0, frame.Width, frame.Height);
            if (place.Width < 30)
            {
                return false;
            }

            using var area = new Mat(frame, place);
            using var hsv = new Mat();
            using var letters = new Mat();
            Cv2.CvtColor(area, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(78, 90, 215), new Scalar(94, 255, 255), letters);
            return Cv2.CountNonZero(letters) >= place.Width * place.Height * 0.02;
        }

        /// <summary>選ばれている行（黄色）か。昼の枯れ草も薄い黄色なので、ほかに手がかりがない時は saturation を 180 にする（行は約 217、草は約 124）。</summary>
        public static bool IsSelected(Mat frame, Rect area, int saturation = 120)
        {
            using var row = new Mat(frame, area);
            using var hsv = new Mat();
            using var yellow = new Mat();
            Cv2.CvtColor(row, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(18, saturation, 150), new Scalar(38, 255, 255), yellow);
            return Cv2.CountNonZero(yellow) >= area.Width * area.Height * 0.5;
        }
    }
}
