using OpenCvSharp;

namespace AutoGameApprication.Navigation
{
    /// <summary>マップのテラスタル（テラレイドの結晶）の印と、目的地の旗。</summary>
    public static class MapTerastal
    {
        private const string Prefix = "terastal_";

        /// <summary>見本は小さい画面から切り出してあるので、1280x720 ではこの倍率で合う（実機の画面 16 個で 0.87〜0.95）。</summary>
        public static readonly double[] IconScales = { 1.25, 1.3 };

        /// <summary>別のタイプの見本は高くても 0.80 なので、それより上にする。</summary>
        public const double IconThreshold = 0.82;

        /// <summary>旗の印（六角形）の真ん中から、指している地点までの下向きの長さ。</summary>
        private const double FlagAnchorY = 30;

        /// <summary>見本のファイル名（terastal_*.png）と、画面に出すタイプの名前。</summary>
        public static readonly IReadOnlyList<(string Kind, string Name)> Types = new[]
        {
            ("normal", "ノーマル"), ("fire", "ほのお"), ("water", "みず"), ("electric", "でんき"), ("grass", "くさ"), ("ice", "こおり"),
            ("fighting", "かくとう"), ("poison", "どく"), ("ground", "じめん"), ("flying", "ひこう"), ("psychic", "エスパー"), ("bug", "むし"),
            ("rock", "いわ"), ("ghost", "ゴースト"), ("dragon", "ドラゴン"), ("dark", "あく"), ("steel", "はがね"), ("fairy", "フェアリー"),
            ("rareicon", "黒い結晶")
        };

        public static bool IsTerastal(string kind) => kind.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

        public static string NameOf(string kind)
        {
            string key = IsTerastal(kind) ? kind[Prefix.Length..] : kind;
            return Types.FirstOrDefault(type => string.Equals(type.Kind, key, StringComparison.OrdinalIgnoreCase)).Name ?? key;
        }

        /// <summary>画面に見える結晶の印。type（"fire" など）を渡すと、そのタイプだけ。</summary>
        public static List<DetectedIcon> Detect(Mat baseBgr, IReadOnlyList<MapIconTemplate> templates, Rect area, string? type = null) =>
            MapVision.DetectIcons(baseBgr, templates.Where(icon => IsTerastal(icon.Name)).ToList(), area, IconThreshold, IconScales)
                .Where(icon => string.IsNullOrEmpty(type) || string.Equals(icon.Kind, Prefix + type, StringComparison.OrdinalIgnoreCase))
                .ToList();

        /// <summary>もう旗が立っている結晶。旗が印の上の方を隠して一致度が下がるので、旗の指す所だけを低いしきい値で見る。</summary>
        public static DetectedIcon? FindFlagged(Mat baseBgr, IReadOnlyList<MapIconTemplate> templates, Rect area, string? type = null)
        {
            if (FindFlag(baseBgr, area) is not { } flag)
            {
                return null;
            }

            var near = new Rect((int)flag.X - 32, (int)flag.Y - 32, 64, 64);
            return MapVision.DetectIcons(baseBgr, templates.Where(icon => IsTerastal(icon.Name)).ToList(), near & area, FlaggedThreshold, IconScales)
                .OrderByDescending(icon => icon.Score)
                .Where(icon => string.IsNullOrEmpty(type) || string.Equals(icon.Kind, Prefix + type, StringComparison.OrdinalIgnoreCase))
                .Cast<DetectedIcon?>()
                .FirstOrDefault();
        }

        /// <summary>旗の下の印の一致度は 0.56 くらい（別のタイプは 0.43 まで）。</summary>
        public const double FlaggedThreshold = 0.48;

        /// <summary>画面に見える目的地の旗が指している地点。見えなければ null。カーソルの目が下半分に重なっていてもよい。</summary>
        public static Point2d? FindFlag(Mat baseBgr, Rect area)
        {
            FlagMark? best = FlagMark.FindAll(baseBgr, area).Where(mark => mark.Box.Width is >= 24 and <= 48).OrderByDescending(mark => mark.Score).Cast<FlagMark?>().FirstOrDefault();
            // 下半分が隠れることがあるので、上の端から真ん中を決める。
            return best is { } flag ? new Point2d(flag.Box.X + flag.Box.Width / 2.0, flag.Box.Y + flag.Box.Width * 0.5 + FlagAnchorY) : null;
        }
    }

    /// <summary>目的地の旗の印（朱色の六角形に、クリーム色の旗）。マップとミニマップで同じ色とみなして探す。</summary>
    public readonly record struct FlagMark(Rect Box, double Score)
    {
        public static List<FlagMark> FindAll(Mat bgr, Rect area)
        {
            area = area.Intersect(new Rect(0, 0, bgr.Width, bgr.Height));
            var found = new List<FlagMark>();
            using var region = new Mat(bgr, area);
            using var hsv = new Mat();
            Cv2.CvtColor(region, hsv, ColorConversionCodes.BGR2HSV);
            using var red = new Mat();
            using var cream = new Mat();
            // 朱色とオレンジの間でゆっくり点滅する。
            Cv2.InRange(hsv, new Scalar(3, 145, 160), new Scalar(20, 225, 245), red);
            Cv2.InRange(hsv, new Scalar(10, 10, 185), new Scalar(40, 75, 240), cream);
            using var closed = new Mat();
            using Mat kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(7, 7));
            Cv2.MorphologyEx(red, closed, MorphTypes.Close, kernel);
            using var labels = new Mat();
            using var stats = new Mat();
            using var centers = new Mat();
            int count = Cv2.ConnectedComponentsWithStats(closed, labels, stats, centers);
            for (int i = 1; i < count; i++)
            {
                var box = new Rect(stats.At<int>(i, 0), stats.At<int>(i, 1), stats.At<int>(i, 2), stats.At<int>(i, 3));
                if (box.Width is < 9 or > 48 || box.Height < box.Width * 0.5 || box.Height > box.Width * 1.5)
                {
                    continue;
                }

                using var redPart = new Mat(red, box);
                using var creamPart = new Mat(cream, box);
                double size = box.Width * box.Height;
                double redRatio = Cv2.CountNonZero(redPart) / size, creamRatio = Cv2.CountNonZero(creamPart) / size;
                if (redRatio < 0.3 || creamRatio is < 0.06 or > 0.45)
                {
                    continue;
                }

                found.Add(new FlagMark(new Rect(box.X + area.X, box.Y + area.Y, box.Width, box.Height), redRatio + creamRatio));
            }

            return found;
        }
    }

    public sealed partial class MapNavigator
    {
        /// <summary>
        /// 画面に見える結晶のうち、主人公に一番近いものにカーソルを合わせ、主人公から結晶までの向きと長さ（今の縮尺の px）を返す。
        /// マップを開いて縮尺をそろえた直後（カーソルが主人公の上にある時）に呼ぶ。
        /// </summary>
        public (DetectedIcon Icon, Point2d FromPlayer) AlignToTerastal(string? type, CancellationToken cancellationToken)
        {
            IReadOnlyList<MapIconTemplate> icons = LockIcons ?? _icons;
            Frame current = Frame.Capture(_io, cancellationToken);
            try
            {
                Point2d player = Cursor + _view;
                WakeCursor(ref current, cancellationToken);
                List<DetectedIcon> seen = MapTerastal.Detect(current.Bgr, icons, ShiftArea, type);
                DetectedIcon? weak = null;
                if (MapTerastal.FindFlagged(current.Bgr, icons, ShiftArea, type) is { } flagged && seen.All(icon => MapVision.Distance(icon.Center, flagged.Center) > 20))
                {
                    seen.Add(flagged);
                    weak = flagged;
                }

                if (seen.Count == 0)
                {
                    string wanted = string.IsNullOrEmpty(type) ? "テラスタル" : $"{MapTerastal.NameOf(type)}のテラスタル";
                    throw new NavigationException($"今いる所のまわりのマップに、{wanted}が見つかりません。近くの町などへ飛んでから始めてください。");
                }

                DetectedIcon target = seen.OrderBy(icon => MapVision.Distance(icon.Center, Cursor)).First();
                _log($"テラスタルが {seen.Count} 個見えます。一番近い{MapTerastal.NameOf(target.Kind)}（{DescribeDirection(target.Center - Cursor)}）に合わせます。");
                IReadOnlyList<MapIconTemplate> only = icons.Where(icon => icon.Name == target.Kind).ToList();
                Point2d at = target.Center + _view;
                double far = weak == target ? MapTerastal.FlaggedThreshold : MapTerastal.IconThreshold, close = Math.Min(far, 0.6);
                for (int step = 0; step < 30; step++)
                {
                    Point2d expected = at - _view;
                    // 動いた量の読み違いを、見えている印の場所で直す。カーソルと重なると見えないことがある。
                    double near = MapVision.Distance(expected, Cursor);
                    DetectedIcon? found = MapVision.DetectIcons(current.Bgr, only, ShiftArea, near < 45 ? close : far, MapTerastal.IconScales)
                        .Where(icon => MapVision.Distance(icon.Center, expected) <= 45)
                        .OrderBy(icon => MapVision.Distance(icon.Center, expected))
                        .Cast<DetectedIcon?>()
                        .FirstOrDefault();
                    if (found is { } icon)
                    {
                        _view = at - icon.Center;
                        expected = icon.Center;
                    }

                    Point2d delta = expected - Cursor;
                    double distance = Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
                    if (distance <= 9)
                    {
                        if (found is null && !IconLikeUnderCursor(current))
                        {
                            break;
                        }

                        return (target, at - player);
                    }

                    bool full = distance > 80;
                    double tilt = (full ? 127 : 64) / distance;
                    StickPulse(ref current, (byte)Math.Clamp(Math.Round(128 + delta.X * tilt), 0, 255), (byte)Math.Clamp(Math.Round(128 + delta.Y * tilt), 0, 255),
                        delta * (1 / distance), full ? distance : distance * 0.8, full, cancellationToken);
                }

                throw new NavigationException("テラスタルにカーソルを合わせられませんでした。");
            }
            finally
            {
                current.Dispose();
            }
        }

        /// <summary>開いた直後のマップで、主人公（画面の真ん中）から旗までの向きと長さ。見えなければ null。</summary>
        public Point2d? FlagFromPlayer(CancellationToken cancellationToken)
        {
            using Frame current = Frame.Capture(_io, cancellationToken);
            return MapTerastal.FindFlag(current.Bgr, ShiftArea) is { } flag ? flag - Cursor : null;
        }
    }
}
