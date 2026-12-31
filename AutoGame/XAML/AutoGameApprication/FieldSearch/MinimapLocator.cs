using System.IO;
using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>
    /// 今の場所と画面の向き。X は東、Y は南が +（ミニマップの px。走ると 1 秒に約 5px）。North は、ミニマップの「N」が画面の上から時計回りに何度か。
    /// </summary>
    public readonly record struct MapPosition(double X, double Y, double North)
    {
        public double DistanceTo(double x, double y) => Math.Sqrt((X - x) * (X - x) + (Y - y) * (Y - y));
    }

    /// <summary>
    /// 右下のミニマップを北向きに回し直し、前もって作った島の地図（黒は分からない所）と色と模様で重ねて、今の場所を出す。
    /// ポケモンの絵で隠れた所は地図と色が違うので、外してから合わせ直す。同じ所に立っていれば 0.2px ほどしかゆれない。
    /// </summary>
    public sealed class MinimapLocator : IDisposable
    {
        private const int CenterX = 1159, CenterY = 600;
        private const int Half = 85, Size = Half * 2 + 1;

        /// <summary>重なった所の、色の差の 2 乗（0〜1 の色で 3 色の合計）の平均がこれより大きければ、地図の外にいる。</summary>
        private const double MaxError = 0.006;

        /// <summary>地図とこれより色が違う所は、ポケモンの絵とみなして外す（0〜255）。</summary>
        private const double HiddenDifference = 36;

        /// <summary>外した後に、最初に使えた所のうちこれだけ残っていなければ、合っていない。</summary>
        private const double MinUsable = 0.4;

        private const int Refinements = 3, RefineRange = 6;

        private readonly Mat _map;
        private readonly Mat _known = new(), _square = new(), _knownBytes = new();
        private readonly Mat[] _value;

        /// <summary>ミニマップのうち使う所。主人公の丸、前を示す光の扇、外の輪は除く。</summary>
        private readonly Mat _usable = new(Size, Size, MatType.CV_8UC1, Scalar.All(0));

        /// <summary>「N」の印が回る輪。</summary>
        private readonly Mat _ring = new(RingHalf * 2 + 1, RingHalf * 2 + 1, MatType.CV_8UC1, Scalar.All(0));
        private const int RingHalf = 112;

        public MinimapLocator(string mapPath)
        {
            _map = Cv2.ImDecode(File.ReadAllBytes(mapPath), ImreadModes.Color);
            if (_map.Empty())
            {
                throw new InvalidDataException($"地図「{Path.GetFileName(mapPath)}」を読めません。");
            }

            using var unknown = new Mat();
            Cv2.InRange(_map, Scalar.All(0), Scalar.All(0), unknown);
            Cv2.BitwiseNot(unknown, _knownBytes);
            _knownBytes.ConvertTo(_known, MatType.CV_32FC1, 1 / 255.0);
            _value = SplitColors(_map);
            SumOfSquares(_value, _square);

            Cv2.Circle(_usable, new Point(Half, Half), 77, Scalar.All(255), -1);
            Cv2.Circle(_usable, new Point(Half, Half), 11, Scalar.All(0), -1);
            Cv2.Ellipse(_usable, new Point(Half, Half), new Size(120, 120), -90, -33, 33, Scalar.All(0), -1);
            Cv2.Circle(_ring, new Point(RingHalf, RingHalf), 111, Scalar.All(255), -1);
            Cv2.Circle(_ring, new Point(RingHalf, RingHalf), 78, Scalar.All(0), -1);
        }

        public static string FolderPath => Path.Combine(AppContext.BaseDirectory, "VisionTemplates", "SV", "FieldMaps");

        /// <summary>今の場所。ミニマップが出ていない時と、地図と合わない時は null。</summary>
        public MapPosition? Locate(Mat frame)
        {
            using var screen = new Mat();
            Cv2.Resize(frame, screen, new Size(1280, 720), 0, 0, InterpolationFlags.Area);
            if (ReadNorth(screen) is not { } north)
            {
                return null;
            }

            using Mat part = new Mat(screen, new Rect(CenterX - Half, CenterY - Half, Size, Size)).Clone();
            Cv2.GaussianBlur(part, part, new Size(0, 0), 0.8);
            using Mat turn = Cv2.GetRotationMatrix2D(new Point2f(Half, Half), north, 1);
            using var picture = new Mat();
            using var usable = new Mat();
            Cv2.WarpAffine(part, picture, turn, new Size(Size, Size));
            Cv2.WarpAffine(_usable, usable, turn, new Size(Size, Size));
            Cv2.Threshold(usable, usable, 252, 255, ThresholdTypes.Binary);

            Mat[] colors = SplitColors(picture);
            try
            {
                double total = Cv2.CountNonZero(usable);
                (Point at, double x, double y, double error) = Match(colors, usable, new Rect(0, 0, _map.Width, _map.Height));
                double used = 0;
                for (int i = 0; i < Refinements; i++)
                {
                    using Mat visible = FindVisible(picture, usable, at);
                    used = Cv2.CountNonZero(visible);
                    if (used < total * MinUsable)
                    {
                        return null;
                    }

                    int left = Math.Max(0, at.X - RefineRange), top = Math.Max(0, at.Y - RefineRange);
                    int right = Math.Min(_map.Width, at.X + RefineRange + Size), bottom = Math.Min(_map.Height, at.Y + RefineRange + Size);
                    (at, x, y, error) = Match(colors, visible, new Rect(left, top, right - left, bottom - top));
                }

                return error > MaxError ? null : new MapPosition(x - (_map.Width - Size) / 2.0, y - (_map.Height - Size) / 2.0, north);
            }
            finally
            {
                DisposeAll(colors);
            }
        }

        /// <summary>地図のその場所と色が近い所。境目に残る絵のふちも外す。</summary>
        private Mat FindVisible(Mat picture, Mat usable, Point at)
        {
            var area = new Rect(at, new Size(Size, Size));
            using Mat map = new Mat(_map, area);
            using Mat known = new Mat(_knownBytes, area);
            using var difference = new Mat();
            Cv2.Absdiff(map, picture, difference);
            var visible = new Mat();
            Cv2.InRange(difference, Scalar.All(0), Scalar.All(HiddenDifference), visible);
            Cv2.BitwiseAnd(visible, usable, visible);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            Cv2.Erode(visible, visible, kernel);
            Cv2.BitwiseAnd(visible, known, visible);
            return visible;
        }

        /// <summary>area の中でずらしながら、mask の所だけで差の 2 乗の平均が最も小さい場所を探す。</summary>
        private (Point At, double X, double Y, double Error) Match(Mat[] colors, Mat mask, Rect area)
        {
            using var weight = new Mat();
            mask.ConvertTo(weight, MatType.CV_32FC1, 1 / 255.0);
            using var error = new Mat();
            using (Mat square = new Mat(_square, area))
            {
                Cv2.MatchTemplate(square, weight, error, TemplateMatchModes.CCorr);
            }

            using var weightedSquare = new Mat(Size, Size, MatType.CV_32FC1, Scalar.All(0));
            for (int i = 0; i < 3; i++)
            {
                using var weighted = new Mat();
                Cv2.Multiply(colors[i], weight, weighted);
                using var squared = new Mat();
                Cv2.Multiply(weighted, colors[i], squared);
                Cv2.Add(weightedSquare, squared, weightedSquare);
                using Mat value = new Mat(_value[i], area);
                using var both = new Mat();
                Cv2.MatchTemplate(value, weighted, both, TemplateMatchModes.CCorr);
                Cv2.ScaleAdd(both, -2, error, error);
            }

            using Mat known = new Mat(_known, area);
            using var rest = new Mat();
            using var count = new Mat();
            Cv2.MatchTemplate(known, weightedSquare, rest, TemplateMatchModes.CCorr);
            Cv2.MatchTemplate(known, weight, count, TemplateMatchModes.CCorr);
            Cv2.Add(error, rest, error);
            double least = Cv2.CountNonZero(mask) * 0.6;
            for (int y = 0; y < error.Rows; y++)
            {
                for (int x = 0; x < error.Cols; x++)
                {
                    float n = count.At<float>(y, x);
                    error.Set(y, x, n < least ? 9f : error.At<float>(y, x) / Math.Max(n, 1));
                }
            }

            Cv2.MinMaxLoc(error, out double best, out _, out Point at, out _);
            double dx = 0, dy = 0;
            if (at.X > 0 && at.X < error.Cols - 1 && at.Y > 0 && at.Y < error.Rows - 1)
            {
                dx = Peak(error.At<float>(at.Y, at.X - 1), best, error.At<float>(at.Y, at.X + 1));
                dy = Peak(error.At<float>(at.Y - 1, at.X), best, error.At<float>(at.Y + 1, at.X));
            }

            return (new Point(area.X + at.X, area.Y + at.Y), area.X + at.X + dx, area.Y + at.Y + dy, best);
        }

        private static Mat[] SplitColors(Mat image)
        {
            using var value = new Mat();
            image.ConvertTo(value, MatType.CV_32FC3, 1 / 255.0);
            return Cv2.Split(value);
        }

        private static void SumOfSquares(Mat[] colors, Mat result)
        {
            using var sum = new Mat(colors[0].Size(), MatType.CV_32FC1, Scalar.All(0));
            foreach (Mat color in colors)
            {
                using var squared = new Mat();
                Cv2.Multiply(color, color, squared);
                Cv2.Add(sum, squared, sum);
            }

            sum.CopyTo(result);
        }

        private static void DisposeAll(IEnumerable<Mat> mats)
        {
            foreach (Mat mat in mats)
            {
                mat.Dispose();
            }
        }

        private static double Peak(double before, double center, double after)
        {
            double bend = before + after - 2 * center;
            return bend <= 0 ? 0 : 0.5 * (before - after) / bend;
        }

        private double? ReadNorth(Mat screen)
        {
            using Mat corner = new Mat(screen, new Rect(CenterX - RingHalf, CenterY - RingHalf, RingHalf * 2 + 1, RingHalf * 2 + 1) & new Rect(0, 0, screen.Width, screen.Height));
            using var part = new Mat();
            Cv2.CvtColor(corner, part, ColorConversionCodes.BGR2HSV);
            using var green = new Mat();
            Cv2.InRange(part, new Scalar(55, 150, 150), new Scalar(75, 255, 255), green);
            using Mat ring = new Mat(_ring, new Rect(0, 0, part.Width, part.Height));
            Cv2.BitwiseAnd(green, ring, green);
            Moments moments = Cv2.Moments(green, true);
            if (moments.M00 is < 300 or > 1500)
            {
                return null;
            }

            double angle = Math.Atan2(moments.M10 / moments.M00 - RingHalf, RingHalf - moments.M01 / moments.M00) * 180 / Math.PI;
            return (angle + 360) % 360;
        }

        public void Dispose() => DisposeAll(_value.Concat(new[] { _map, _known, _knownBytes, _square, _usable, _ring }));
    }
}
