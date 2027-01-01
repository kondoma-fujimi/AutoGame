using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>右下のミニマップの読み方（1280x720 での位置）。どの場所でも使える。</summary>
    public static class MinimapView
    {
        public const int CenterX = 1159, CenterY = 600;

        /// <summary>「N」の印が回る輪。</summary>
        private const int RingInner = 78, RingOuter = 111;

        /// <summary>
        /// ミニマップの外にある目的地の旗は、ふち（真ん中から約 92px）に出て、向きだけを示す。これより外の旗はそうみなす。
        /// 中にある目的地の旗は、指している所より 28px 上に描かれる。
        /// </summary>
        public const double EdgeRadius = 88;

        /// <summary>ふちに旗が出ている目的地は、少なくともこれだけ離れている。</summary>
        public const double EdgeDistance = 60;

        /// <summary>マップの左から 2 番目の縮尺の 1px が、ミニマップの何 px か（湖の小島で測った。3 番目の縮尺が 1.15 倍の大きさ）。</summary>
        public const double PixelsPerMapPixel = 2 / 1.15;

        /// <summary>「N」が画面の上から時計回りに何度か。ミニマップが出ていなければ null。</summary>
        public static double? ReadNorth(Mat screen)
        {
            Rect area = new Rect(CenterX - RingOuter - 1, CenterY - RingOuter - 1, RingOuter * 2 + 3, RingOuter * 2 + 3) & new Rect(0, 0, screen.Width, screen.Height);
            using Mat corner = new Mat(screen, area);
            using var hsv = new Mat();
            Cv2.CvtColor(corner, hsv, ColorConversionCodes.BGR2HSV);
            using var green = new Mat();
            Cv2.InRange(hsv, new Scalar(55, 150, 150), new Scalar(75, 255, 255), green);
            using var ring = new Mat(green.Size(), MatType.CV_8UC1, Scalar.All(0));
            var center = new Point(CenterX - area.X, CenterY - area.Y);
            Cv2.Circle(ring, center, RingOuter, Scalar.All(255), -1);
            Cv2.Circle(ring, center, RingInner, Scalar.All(0), -1);
            Cv2.BitwiseAnd(green, ring, green);
            Moments moments = Cv2.Moments(green, true);
            if (moments.M00 is < 300 or > 1500)
            {
                return null;
            }

            double angle = Math.Atan2(moments.M10 / moments.M00 - center.X, center.Y - moments.M01 / moments.M00) * 180 / Math.PI;
            return (angle + 360) % 360;
        }

        /// <summary>ミニマップの旗の、主人公からの位置（北が上。X は東、Y は南が +）。expected（北が上）があれば、向きの近いものを選ぶ。</summary>
        public static Point2d? FindFlag(Mat screen, double north, Point2d? expected = null)
        {
            var area = new Rect(CenterX - 120, CenterY - 120, 240, 240);
            return FlagMark.FindAll(screen, area)
                .Where(mark => mark.Box.Width <= 44)
                .Select(mark => (Mark: mark, At: Turn(new Point2d(mark.Box.X + mark.Box.Width / 2.0 - CenterX, mark.Box.Y + mark.Box.Height / 2.0 - CenterY), -north)))
                .Where(item => Length(item.At) <= 118)
                .OrderByDescending(item => item.Mark.Score - (expected is { } wanted ? AngleBetween(item.At, wanted) / 90 : 0))
                .Select(item => (Point2d?)item.At)
                .FirstOrDefault();
        }

        /// <summary>ミニマップに見える結晶の印の、主人公からの位置（北が上）。icons は探すタイプの見本だけを渡す。</summary>
        public static List<Point2d> FindCrystals(Mat screen, double north, IReadOnlyList<MapIconTemplate> icons) =>
            MapVision.DetectIcons(screen, icons, new Rect(CenterX - 110, CenterY - 110, 220, 220), CrystalThreshold, MapTerastal.IconScales)
                .Select(icon => Turn(new Point2d(icon.Center.X - CenterX, icon.Center.Y - CenterY), -north))
                .ToList();

        /// <summary>印の上の方が旗に隠れるので低い（隠れていると 0.69〜0.73、全部見えると 0.89〜0.97）。その分、呼び出し側で場所も確かめる。</summary>
        private const double CrystalThreshold = 0.62;

        /// <summary>ミニマップの旗の真ん中から、指している所までの下向きの長さ。</summary>
        public const double FlagAnchorY = 28;

        /// <summary>画面の向き（Y は下が +）で、時計回りに degrees 度回す。</summary>
        public static Point2d Turn(Point2d vector, double degrees)
        {
            double radians = degrees * Math.PI / 180, cos = Math.Cos(radians), sin = Math.Sin(radians);
            return new Point2d(vector.X * cos - vector.Y * sin, vector.X * sin + vector.Y * cos);
        }

        public static double Length(Point2d vector) => Math.Sqrt(vector.X * vector.X + vector.Y * vector.Y);

        public static double AngleBetween(Point2d a, Point2d b)
        {
            double product = Length(a) * Length(b);
            return product < 1e-6 ? 0 : Math.Acos(Math.Clamp((a.X * b.X + a.Y * b.Y) / product, -1, 1)) * 180 / Math.PI;
        }
    }

    /// <summary>
    /// 続けて見たミニマップの絵のずれから、動いた量を積み上げる。前もって作った地図が要らないので、どこでも使える。
    /// 少しずつ読み違いがたまるので、旗が見えている間はその位置で直す。
    /// </summary>
    public sealed class MinimapOdometer : IDisposable
    {
        private const int Half = 74, Size = Half * 2 + 1;

        /// <summary>1 回に測れるずれ（px）。</summary>
        private const int Range = 14;

        /// <summary>比べる元の絵は、これだけ動くまで使い続ける。止まっている時のゆれがたまらない。</summary>
        private const double KeyDistance = 6;

        private const double MinScore = 0.55;

        /// <summary>比べる範囲の半径。ふちまで使うと、動いた時に外へ出る所が合わず、湖の上（陸がふちにだけ見える）でずれを小さく読む。</summary>
        private const int Reach = 64;

        private readonly Mat _usable = new(Size, Size, MatType.CV_8UC1, Scalar.All(0));
        private Mat? _key;
        private Mat? _keyMask;
        private Point2d _fromKey;

        public MinimapOdometer()
        {
            var center = new Point(Half, Half);
            Cv2.Circle(_usable, center, Reach, Scalar.All(255), -1);
            Cv2.Circle(_usable, center, 13, Scalar.All(0), -1);
            // 前を示す光の扇。
            Cv2.Ellipse(_usable, center, new Size(120, 120), -90, -33, 33, Scalar.All(0), -1);
        }

        public void Reset()
        {
            _key?.Dispose();
            _keyMask?.Dispose();
            _key = _keyMask = null;
            _fromKey = default;
        }

        /// <summary>前に呼んだ時から動いた量（北が上。X は東、Y は南が +）。模様が無くて測れなければ null。初めての時は 0。</summary>
        public Point2d? Update(Mat screen, double north)
        {
            using var part = new Mat(screen, new Rect(MinimapView.CenterX - Half, MinimapView.CenterY - Half, Size, Size));
            using Mat turn = Cv2.GetRotationMatrix2D(new Point2f(Half, Half), north, 1);
            var picture = new Mat();
            var mask = new Mat();
            Cv2.WarpAffine(part, picture, turn, new Size(Size, Size));
            Cv2.GaussianBlur(picture, picture, new Size(0, 0), 1);
            Cv2.WarpAffine(_usable, mask, turn, new Size(Size, Size), InterpolationFlags.Nearest);
            if (_key is null || _keyMask is null)
            {
                SetKey(picture, mask);
                return new Point2d();
            }

            Point2d? found = Shift(_key, _keyMask, picture);
            if (found is not { } total)
            {
                SetKey(picture, mask);
                return null;
            }

            Point2d moved = total - _fromKey;
            _fromKey = total;
            if (MinimapView.Length(total) >= KeyDistance)
            {
                SetKey(picture, mask);
            }
            else
            {
                picture.Dispose();
                mask.Dispose();
            }

            return moved;
        }

        private void SetKey(Mat picture, Mat mask)
        {
            Reset();
            _key = picture;
            _keyMask = mask;
        }

        /// <summary>key の真ん中の絵が、picture のどこに見えるか。絵が左へ動いた分だけ、主人公は右へ動いている。</summary>
        private static Point2d? Shift(Mat key, Mat keyMask, Mat picture)
        {
            var inner = new Rect(Range, Range, Size - Range * 2, Size - Range * 2);
            using var template = new Mat(key, inner);
            using var mask = new Mat(keyMask, inner);
            Cv2.MeanStdDev(template, out _, out Scalar deviation, mask);
            if (deviation.Val0 + deviation.Val1 + deviation.Val2 < 12)
            {
                return null;
            }

            using var three = new Mat();
            Cv2.Merge(new[] { mask, mask, mask }, three);
            using var result = new Mat();
            Cv2.MatchTemplate(picture, template, result, TemplateMatchModes.CCoeffNormed, three);
            Cv2.PatchNaNs(result, 0);
            Cv2.MinMaxLoc(result, out _, out double best, out _, out Point at);
            if (best is < MinScore or > 1.01)
            {
                return null;
            }

            double dx = 0, dy = 0;
            if (at.X > 0 && at.X < result.Cols - 1 && at.Y > 0 && at.Y < result.Rows - 1)
            {
                dx = Peak(result.At<float>(at.Y, at.X - 1), best, result.At<float>(at.Y, at.X + 1));
                dy = Peak(result.At<float>(at.Y - 1, at.X), best, result.At<float>(at.Y + 1, at.X));
            }

            return new Point2d(Range - at.X - dx, Range - at.Y - dy);
        }

        private static double Peak(double before, double center, double after)
        {
            double bend = before + after - 2 * center;
            return bend >= 0 ? 0 : 0.5 * (before - after) / bend;
        }

        public void Dispose()
        {
            Reset();
            _usable.Dispose();
        }
    }
}
