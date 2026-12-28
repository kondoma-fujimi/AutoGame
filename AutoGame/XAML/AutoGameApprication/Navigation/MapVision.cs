using System.IO;
using OpenCvSharp;

namespace AutoGameApprication.Navigation
{
    /// <summary>
    /// そらをとぶアイコンの見本（カラー、1280x720 基準の大きさ）。
    /// VisionTemplates/SV/MapIcons/*.png を読み込む。ファイル名（拡張子なし）がアイコンの種類名になる。
    /// </summary>
    public sealed class MapIconTemplate : IDisposable
    {
        private readonly Dictionary<double, Mat> _scaled = new();
        private readonly Dictionary<double, Mat> _scaledMasks = new();

        public MapIconTemplate(string name, Mat bgr, Mat? mask = null)
        {
            Name = name;
            Image = bgr;
            Mask = mask;
        }

        public string Name { get; }

        /// <summary>BGR 3 チャンネルの画像。</summary>
        public Mat Image { get; }

        /// <summary>
        /// 見本の周りが透明な PNG のとき、アイコンの部分だけを 255 にした照合用のマスク（3 チャンネル）。透明な部分が無ければ null。
        /// 透明な部分（地図が写っていた所）は照合に使わないので、どこの地図の上でも同じように合う。
        /// </summary>
        public Mat? Mask { get; }

        /// <summary>Scaled と同じ倍率のマスク（Mask が無ければ null）。</summary>
        public Mat? ScaledMask(double scale)
        {
            if (Mask is null || Math.Abs(scale - 1.0) < 0.001)
            {
                return Mask;
            }

            if (!_scaledMasks.TryGetValue(scale, out Mat? scaled))
            {
                scaled = new Mat();
                Cv2.Resize(Mask, scaled, new Size(), scale, scale, InterpolationFlags.Nearest);
                _scaledMasks[scale] = scaled;
            }

            return scaled;
        }

        /// <summary>
        /// PNG を読む。アルファ（透明）があれば、透明でない部分をマスクにする。全部不透明ならマスクは null。
        /// </summary>
        public static (Mat Bgr, Mat? Mask) ReadWithMask(string path)
        {
            Mat raw = Cv2.ImRead(path, ImreadModes.Unchanged);
            if (raw.Empty() || raw.Channels() != 4)
            {
                if (!raw.Empty() && raw.Channels() == 3)
                {
                    return (raw, null);
                }

                raw.Dispose();
                return (Cv2.ImRead(path, ImreadModes.Color), null);
            }

            var bgr = new Mat();
            Cv2.CvtColor(raw, bgr, ColorConversionCodes.BGRA2BGR);
            using Mat alpha = raw.ExtractChannel(3);
            raw.Dispose();
            using var single = new Mat();
            Cv2.Threshold(alpha, single, 127, 255, ThresholdTypes.Binary);
            if (Cv2.CountNonZero(single) == single.Rows * single.Cols)
            {
                return (bgr, null);
            }

            // 照合はアイコンの部分（不透明な所）だけで行う。透明な所の色（元の地図）は残してあるが使わない。
            var mask = new Mat();
            Cv2.Merge(new[] { single, single, single }, mask);
            return (bgr, mask);
        }

        public Mat Scaled(double scale)
        {
            if (Math.Abs(scale - 1.0) < 0.001)
            {
                return Image;
            }

            if (!_scaled.TryGetValue(scale, out Mat? scaled))
            {
                scaled = new Mat();
                Cv2.Resize(Image, scaled, new Size(), scale, scale, scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
                _scaled[scale] = scaled;
            }

            return scaled;
        }

        public void Dispose()
        {
            Image.Dispose();
            Mask?.Dispose();
            foreach (Mat scaled in _scaled.Values.Concat(_scaledMasks.Values))
            {
                scaled.Dispose();
            }

            _scaled.Clear();
            _scaledMasks.Clear();
        }

        public const string DirectoryName = "MapIcons";

        /// <summary>MapIcons の中のプレイヤーのアイコン（player.png）。そらをとぶのアイコンとしては使わない。</summary>
        public const string PlayerIconName = "player";

        /// <summary>MapIcons の中のカーソルの見本（cursol.png / cursor.png）。そらをとぶのアイコンとしては使わない。</summary>
        public static readonly string[] CursorIconNames = { "cursol", "cursor" };

        /// <summary>MapIcons の中の、マップを開いた直後のプレイヤーの上の照準の見本。</summary>
        public const string CursorOnPlayerIconName = "cursol_on_player";

        /// <summary>そらをとぶアイコンの見本に入れないファイル名か（プレイヤー・カーソル・プレイヤーの上の照準）。</summary>
        public static bool IsSpecialIcon(string nameWithoutExtension) =>
            // 札（吹き出し）の見本（pokecenter_popup・fly_popup・popup_detail）はアイコンではない。
            nameWithoutExtension.Contains("popup", StringComparison.OrdinalIgnoreCase) ||
            nameWithoutExtension.Contains("huda", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(nameWithoutExtension, PlayerIconName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(nameWithoutExtension, CursorOnPlayerIconName, StringComparison.OrdinalIgnoreCase) ||
            CursorIconNames.Any(name => string.Equals(nameWithoutExtension, name, StringComparison.OrdinalIgnoreCase));

        /// <summary>そらをとぶ先になるアイコンか（fly*・pokecenter*）。それ以外（テラスタル・アジトなど）はカーソルが吸い付くだけ。</summary>
        public static bool IsFlyTarget(string nameWithoutExtension) =>
            nameWithoutExtension.StartsWith("fly", StringComparison.OrdinalIgnoreCase) ||
            nameWithoutExtension.StartsWith("pokecenter", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// フォルダー内の PNG を読み込む。フォルダーが無ければ空。
        /// 既定ではそらをとぶ先（fly・pokecenter）だけ。allLockIcons なら、カーソルが吸い付くアイコン全部（プレイヤー・カーソル以外）。
        /// </summary>
        public static List<MapIconTemplate> LoadFrom(string directory, bool allLockIcons = false)
        {
            var templates = new List<MapIconTemplate>();
            if (!Directory.Exists(directory))
            {
                return templates;
            }

            foreach (string path in Directory.EnumerateFiles(directory, "*.png").Order(StringComparer.Ordinal))
            {
                // プレイヤーのアイコンはそらをとぶ場所ではないので、見本に入れない（MapReference が現在地探しに使う）。
                string name = Path.GetFileNameWithoutExtension(path);
                if (IsSpecialIcon(name) || (!allLockIcons && !IsFlyTarget(name)))
                {
                    continue;
                }

                (Mat image, Mat? mask) = ReadWithMask(path);
                if (image.Empty())
                {
                    image.Dispose();
                    mask?.Dispose();
                    continue;
                }

                templates.Add(new MapIconTemplate(Path.GetFileNameWithoutExtension(path), image, mask));
            }

            return templates;
        }

        /// <summary>実行フォルダーの VisionTemplates/SV/MapIcons を読み込む。</summary>
        public static List<MapIconTemplate> LoadDefault(bool allLockIcons = false) =>
            LoadFrom(Path.Combine(AutoGameApprication.Automation.Vision.ScreenTemplateCatalog.DefaultDirectory, DirectoryName), allLockIcons);
    }

    /// <summary>
    /// マップのカーソル（虫めがねの形）の見本。MapIcons/cursol.png（または cursor.png）。
    /// 見本の周りの海の色は合わせに使わない（色の違う輪・顔だけで合わせる）。中心がカーソルの指す点。
    /// </summary>
    public sealed class MapCursorTemplate : IDisposable
    {
        private readonly Mat _image;
        private readonly Mat _mask;

        // 輪と顔だけの見本（外側の色の弧を除く）。全体図ではカーソルに色の弧が無い。
        private readonly Mat _innerMask;

        private MapCursorTemplate(Mat image, Mat mask)
        {
            _image = image;
            _mask = mask;
            _innerMask = mask.Clone();
            // 輪の中心（見本の幅の半分、高さの 52%）から見本の幅の 1/3 より外を除く。
            var center = new Point(image.Width / 2, (int)(image.Height * 0.52));
            int radius = image.Width / 3;
            using var keep = new Mat(mask.Size(), MatType.CV_8UC1, Scalar.All(0));
            Cv2.Circle(keep, center, radius, Scalar.All(255), -1);
            Cv2.BitwiseAnd(_innerMask, keep, _innerMask);
        }

        /// <summary>見本の画像（確認ツールでカーソルを描くのに使う）。</summary>
        public Mat Image => _image;
        public Mat Mask => _mask;

        /// <summary>見本を何倍にして探すか。cursol.png は 1280x720 より小さい画面から切り出したので 1.3 倍くらいで合う。</summary>
        public double[] Scales { get; set; } = { 1.0, 1.1, 1.2, 1.25, 1.3, 1.35, 1.4, 1.5 };

        /// <summary>前に一番よく合った倍率（次からはその前後だけ探す）。</summary>
        public double? BestScale { get; private set; }

        public static MapCursorTemplate? LoadFrom(string directory)
        {
            foreach (string name in MapIconTemplate.CursorIconNames)
            {
                string path = Path.Combine(directory, name + ".png");
                if (!File.Exists(path))
                {
                    continue;
                }

                Mat image = Cv2.ImRead(path, ImreadModes.Color);
                if (image.Empty())
                {
                    image.Dispose();
                    continue;
                }

                var template = new MapCursorTemplate(image, BuildMask(image));
                template.LoadOnPlayer(directory);
                return template;
            }

            return null;
        }

        public static MapCursorTemplate? LoadDefault() =>
            LoadFrom(Path.Combine(AutoGameApprication.Automation.Vision.ScreenTemplateCatalog.DefaultDirectory, MapIconTemplate.DirectoryName));

        private static Mat BuildMask(Mat image)
        {
            // 縁の色（海など背景）の中央値から離れた色だけを使う。
            var border = new List<Vec3b>();
            var indexer = image.GetGenericIndexer<Vec3b>();
            for (int x = 0; x < image.Width; x++)
            {
                border.Add(indexer[0, x]);
                border.Add(indexer[image.Height - 1, x]);
            }

            for (int y = 0; y < image.Height; y++)
            {
                border.Add(indexer[y, 0]);
                border.Add(indexer[y, image.Width - 1]);
            }

            double Median(Func<Vec3b, byte> channel)
            {
                List<byte> values = border.Select(channel).OrderBy(v => v).ToList();
                return values[values.Count / 2];
            }

            double b = Median(c => c.Item0), g = Median(c => c.Item1), r = Median(c => c.Item2);
            var mask = new Mat(image.Size(), MatType.CV_8UC1, Scalar.All(0));
            var maskIndexer = mask.GetGenericIndexer<byte>();
            for (int y = 0; y < image.Height; y++)
            {
                for (int x = 0; x < image.Width; x++)
                {
                    Vec3b c = indexer[y, x];
                    double distance = Math.Sqrt((c.Item0 - b) * (c.Item0 - b) + (c.Item1 - g) * (c.Item1 - g) + (c.Item2 - r) * (c.Item2 - r));
                    maskIndexer[y, x] = distance > 60 ? (byte)255 : (byte)0;
                }
            }

            using Mat kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            Cv2.Dilate(mask, mask, kernel);
            return mask;
        }

        /// <summary>
        /// baseBgr（1280x720）の area の中でカーソルを探す。見つからなければ null。
        /// </summary>
        public (Point2d Center, double Score)? Find(Mat baseBgr, Rect area, double threshold = 0.6, bool innerOnly = false)
        {
            area = area.Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
            IEnumerable<double> scales = BestScale is double known
                ? new[] { known * 0.95, known, known * 1.05 }
                : Scales;
            (Point2d Center, double Score, double Scale) best = (default, 0, 0);
            using var region = new Mat(baseBgr, area);
            foreach (double scale in scales)
            foreach (Mat baseMask in innerOnly ? new[] { _innerMask } : new[] { _mask, _innerMask })
            {
                using var image = new Mat();
                using var mask = new Mat();
                Cv2.Resize(_image, image, new Size(), scale, scale, InterpolationFlags.Linear);
                Cv2.Resize(baseMask, mask, new Size(), scale, scale, InterpolationFlags.Nearest);
                if (image.Width >= region.Width || image.Height >= region.Height)
                {
                    continue;
                }

                using var result = new Mat();
                Cv2.MatchTemplate(region, image, result, TemplateMatchModes.CCoeffNormed, mask);
                Cv2.PatchNaNs(result, 0);
                Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
                if (max <= 1.0 && max > best.Score)
                {
                    best = (new Point2d(area.X + location.X + image.Width / 2.0, area.Y + location.Y + image.Height / 2.0), max, scale);
                }
            }

            if (best.Score < threshold)
            {
                return null;
            }

            BestScale = best.Scale;
            return (best.Center, best.Score);
        }

        // マップを開いた直後のプレイヤーの上の照準（MapIcons/cursol_on_player.png）。色の弧だけで合わせる。
        private Mat? _onPlayerImage;
        private Mat? _onPlayerMask;

        /// <summary>プレイヤーの上の照準の見本があるか。</summary>
        public bool HasOnPlayer => _onPlayerImage is not null;

        /// <summary>プレイヤーの上の照準の見本を読み込む（無ければ何もしない）。</summary>
        public void LoadOnPlayer(string directory)
        {
            string path = Path.Combine(directory, MapIconTemplate.CursorOnPlayerIconName + ".png");
            if (!File.Exists(path))
            {
                return;
            }

            Mat image = Cv2.ImRead(path, ImreadModes.Color);
            if (image.Empty())
            {
                image.Dispose();
                return;
            }

            _onPlayerImage?.Dispose();
            _onPlayerMask?.Dispose();
            _onPlayerImage = image;
            _onPlayerMask = BuildArcMask(image);
        }

        /// <summary>
        /// 照準の周りの色の弧（上の緑・左の黄・右の水色・下の赤）だけの見本。
        /// 真ん中（プレイヤーの顔や地名の札）は場所で変わるので使わない。
        /// </summary>
        private static Mat BuildArcMask(Mat image)
        {
            using var hsv = new Mat();
            Cv2.CvtColor(image, hsv, ColorConversionCodes.BGR2HSV);
            var mask = new Mat(image.Size(), MatType.CV_8UC1, Scalar.All(0));
            var hsvIndexer = hsv.GetGenericIndexer<Vec3b>();
            var maskIndexer = mask.GetGenericIndexer<byte>();
            double cx = image.Width / 2.0, cy = image.Height / 2.0;
            double inner = Math.Min(image.Width, image.Height) * 0.3;
            for (int y = 0; y < image.Height; y++)
            {
                for (int x = 0; x < image.Width; x++)
                {
                    Vec3b c = hsvIndexer[y, x];
                    double r = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                    maskIndexer[y, x] = c.Item1 > 110 && c.Item2 > 170 && r >= inner ? (byte)255 : (byte)0;
                }
            }

            return mask;
        }

        /// <summary>
        /// baseBgr（1280x720）の area の中で、プレイヤーの上の照準（マップを開いた直後の見た目）を探す。見つからなければ null。
        /// </summary>
        public (Point2d Center, double Score)? FindOnPlayer(Mat baseBgr, Rect area, double threshold = 0.55)
        {
            if (_onPlayerImage is null || _onPlayerMask is null)
            {
                return null;
            }

            area = area.Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
            (Point2d Center, double Score) best = (default, 0);
            using var region = new Mat(baseBgr, area);
            foreach (double scale in Scales)
            {
                using var image = new Mat();
                using var mask = new Mat();
                Cv2.Resize(_onPlayerImage, image, new Size(), scale, scale, InterpolationFlags.Linear);
                Cv2.Resize(_onPlayerMask, mask, new Size(), scale, scale, InterpolationFlags.Nearest);
                if (image.Width >= region.Width || image.Height >= region.Height)
                {
                    continue;
                }

                using var result = new Mat();
                Cv2.MatchTemplate(region, image, result, TemplateMatchModes.CCoeffNormed, mask);
                Cv2.PatchNaNs(result, 0);
                Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
                if (max <= 1.0 && max > best.Score)
                {
                    best = (new Point2d(area.X + location.X + image.Width / 2.0, area.Y + location.Y + image.Height / 2.0), max);
                }
            }

            return best.Score >= threshold ? best : null;
        }

        public void Dispose()
        {
            _image.Dispose();
            _mask.Dispose();
            _innerMask.Dispose();
            _onPlayerImage?.Dispose();
            _onPlayerMask?.Dispose();
        }
    }

    /// <summary>画面上で見つけたアイコン（1280x720 基準の中心座標）。</summary>
    public readonly record struct DetectedIcon(Point2d Center, string Kind, double Score);

    /// <summary>
    /// マップ画面の画像処理（アイコン検出、マップの動いた量、地図の中での今の画面の位置）。
    /// 座標はすべて 1280x720 に縮小・拡大した画像上の値。
    /// </summary>
    public static class MapVision
    {
        /// <summary>キャプチャ画像を 1280x720 の BGR にする。</summary>
        public static Mat ToBaseBgr(Mat frame)
        {
            var resized = new Mat();
            if (frame.Width == NavigationImages.BaseWidth && frame.Height == NavigationImages.BaseHeight)
            {
                frame.CopyTo(resized);
            }
            else
            {
                InterpolationFlags interpolation = frame.Width > NavigationImages.BaseWidth ? InterpolationFlags.Area : InterpolationFlags.Linear;
                Cv2.Resize(frame, resized, new Size(NavigationImages.BaseWidth, NavigationImages.BaseHeight), 0, 0, interpolation);
            }

            switch (resized.Channels())
            {
                case 3:
                    return resized;
                case 4:
                {
                    var bgr = new Mat();
                    Cv2.CvtColor(resized, bgr, ColorConversionCodes.BGRA2BGR);
                    resized.Dispose();
                    return bgr;
                }
                default:
                {
                    var bgr = new Mat();
                    Cv2.CvtColor(resized, bgr, ColorConversionCodes.GRAY2BGR);
                    resized.Dispose();
                    return bgr;
                }
            }
        }

        public static Mat ToGray(Mat baseBgr)
        {
            var gray = new Mat();
            Cv2.CvtColor(baseBgr, gray, ColorConversionCodes.BGR2GRAY);
            return gray;
        }

        /// <summary>
        /// 範囲内のそらをとぶアイコンをすべて探す。同じ場所で複数の見本・倍率が当たったときは一致度の高い方だけ残す。
        /// </summary>
        public static List<DetectedIcon> DetectIcons(
            Mat baseBgr,
            IReadOnlyList<MapIconTemplate> templates,
            Rect area,
            double threshold,
            IReadOnlyList<double> scales)
        {
            area = area.Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
            var found = new List<(DetectedIcon Icon, double Radius)>();
            using var region = new Mat(baseBgr, area);
            foreach (MapIconTemplate template in templates)
            {
                foreach (double scale in scales.Count == 0 ? new[] { 1.0 } : scales)
                {
                    Mat image = template.Scaled(scale);
                    if (image.Width > area.Width || image.Height > area.Height)
                    {
                        continue;
                    }

                    using var result = new Mat();
                    Cv2.MatchTemplate(region, image, result, TemplateMatchModes.CCoeffNormed);
                    Cv2.PatchNaNs(result, 0);
                    Mat? mask = template.ScaledMask(scale);
                    // 周りが透明な見本は、まず全体で候補を拾い（低めのしきい値）、候補の所だけアイコンの部分で照合し直す。
                    // （マスク付きの照合を画面全体にかけると 20 倍以上遅い。）
                    double pickThreshold = mask is null ? threshold : Math.Max(0.35, threshold - MaskedPickMargin);
                    int candidates = 0;
                    for (int i = 0; i < 64; i++)
                    {
                        Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
                        if (max < pickThreshold || (mask is not null && ++candidates > 24))
                        {
                            break;
                        }

                        // 同じアイコンの周りをもう一度拾わないよう消す。
                        Cv2.Rectangle(result,
                            new Rect(location.X - image.Width / 2, location.Y - image.Height / 2, image.Width, image.Height),
                            Scalar.All(0), -1);
                        Point2d center;
                        if (mask is not null)
                        {
                            if (MaskedScore(baseBgr, image, mask, new Point(area.X + location.X, area.Y + location.Y)) is not (double score, Point2d masked) || score < threshold)
                            {
                                continue;
                            }

                            max = score;
                            center = masked;
                        }
                        else
                        {
                            center = new Point2d(area.X + location.X + image.Width / 2.0, area.Y + location.Y + image.Height / 2.0);
                        }

                        found.Add((new DetectedIcon(center, template.Name, max), Math.Max(image.Width, image.Height) * 0.6));
                    }
                }
            }

            var kept = new List<(DetectedIcon Icon, double Radius)>();
            foreach ((DetectedIcon icon, double radius) in found.OrderByDescending(item => item.Icon.Score))
            {
                if (kept.All(other => Distance(other.Icon.Center, icon.Center) > Math.Max(radius, other.Radius)))
                {
                    kept.Add((icon, radius));
                }
            }

            return kept.Select(item => item.Icon).ToList();
        }

        /// <summary>透明な所のある見本で、全体の照合の候補のしきい値をどれだけ下げるか。</summary>
        private const double MaskedPickMargin = 0.2;

        /// <summary>
        /// 候補の左上 topLeft の周り（±4px）で、見本のアイコンの部分（mask）だけで照合する。一致度と中心。範囲外なら null。
        /// </summary>
        private static (double Score, Point2d Center)? MaskedScore(Mat baseBgr, Mat image, Mat mask, Point topLeft)
        {
            const int pad = 4;
            var roi = new Rect(topLeft.X - pad, topLeft.Y - pad, image.Width + pad * 2, image.Height + pad * 2)
                .Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
            if (roi.Width < image.Width || roi.Height < image.Height)
            {
                return null;
            }

            using var region = new Mat(baseBgr, roi);
            using var result = new Mat();
            Cv2.MatchTemplate(region, image, result, TemplateMatchModes.CCoeffNormed, mask);
            Cv2.PatchNaNs(result, 0);
            // マスク付きの照合は、平らな所で 1 を超える値や無限大が出ることがあるので消す。
            Cv2.Threshold(result, result, 1.0, 0, ThresholdTypes.TozeroInv);
            Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
            return (max, new Point2d(roi.X + location.X + image.Width / 2.0, roi.Y + location.Y + image.Height / 2.0));
        }

        /// <summary>
        /// そらをとぶの札（白っぽい角丸の吹き出しに黒い文字）を area の中で探す。見つかればその四角、無ければ null。
        /// 地図の白い地名は文字だけで吹き出しが無いので当たらない（白い所が横長の四角にまとまっているかで見分ける）。
        /// </summary>
        public static Rect? FindPopupBox(Mat baseBgr, Rect area)
        {
            area = area.Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
            if (area.Width <= 0 || area.Height <= 0)
            {
                return null;
            }

            using var region = new Mat(baseBgr, area);
            using var hsv = new Mat();
            Cv2.CvtColor(region, hsv, ColorConversionCodes.BGR2HSV);
            using var mask = new Mat();
            Cv2.InRange(hsv, new Scalar(0, 0, 215), new Scalar(180, 30, 255), mask);
            using Mat kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(9, 5));
            Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
            using var labels = new Mat();
            using var stats = new Mat();
            using var centroids = new Mat();
            int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids);
            Rect? best = null;
            int bestArea = 0;
            for (int i = 1; i < count; i++)
            {
                int x = stats.At<int>(i, 0), y = stats.At<int>(i, 1), w = stats.At<int>(i, 2), h = stats.At<int>(i, 3), a = stats.At<int>(i, 4);
                // 札は横長（文字 3 つ以上）で、中がほぼ白で埋まっている。
                // 探す範囲の縁にかかるもの（画面の上下の帯など）は札ではない。
                bool touchesEdge = x <= 0 || y <= 0 || x + w >= area.Width || y + h >= area.Height;
                if (touchesEdge)
                {
                    continue;
                }

                var box = new Rect(x, y, w, h);
                if (!IsPopupShape(box, a))
                {
                    // 札のすぐ上などの白いマークとつながって 1 つに見えることがあるので、横に長く白い帯の部分だけにして確かめ直す。
                    if (w < 50 || TrimToWideBand(labels, i, box) is not Rect band)
                    {
                        continue;
                    }

                    box = band;
                    using var part = new Mat(labels, box);
                    using Mat same = part.Equals(i).ToMat();
                    a = Cv2.CountNonZero(same);
                    if (!IsPopupShape(box, a))
                    {
                        continue;
                    }
                }

                if (a > bestArea)
                {
                    best = new Rect(area.X + box.X, area.Y + box.Y, box.Width, box.Height);
                    bestArea = a;
                }
            }

            return best;
        }

        /// <summary>札の形（横長で、中がほぼ白で埋まっている）か。</summary>
        private static bool IsPopupShape(Rect box, int whitePixels) =>
            box.Width >= 50 && box.Height is >= 14 and <= 70 && box.Width >= box.Height * 2.5 &&
            whitePixels >= box.Width * box.Height * 0.85;

        /// <summary>
        /// 白い部分のうち、横に長く白い行が続く帯（一番高いもの）を、その帯の中で白い列が続く幅に切り詰めて返す。無ければ null。
        /// </summary>
        private static Rect? TrimToWideBand(Mat labels, int label, Rect box)
        {
            var white = new bool[box.Height, box.Width];
            var rowCounts = new int[box.Height];
            for (int y = 0; y < box.Height; y++)
            {
                for (int x = 0; x < box.Width; x++)
                {
                    if (labels.At<int>(box.Y + y, box.X + x) == label)
                    {
                        white[y, x] = true;
                        rowCounts[y]++;
                    }
                }
            }

            // 札の行は文字で少し欠けるので、一番白い行の 6 割以上を帯とみなす。
            double rowLimit = rowCounts.Max() * 0.6;
            if (LongestRun(box.Height, y => rowCounts[y] >= rowLimit) is not (int top, int height))
            {
                return null;
            }

            var columnCounts = new int[box.Width];
            for (int x = 0; x < box.Width; x++)
            {
                for (int y = top; y < top + height; y++)
                {
                    columnCounts[x] += white[y, x] ? 1 : 0;
                }
            }

            if (LongestRun(box.Width, x => columnCounts[x] >= height * 0.5) is not (int left, int width))
            {
                return null;
            }

            return new Rect(box.X + left, box.Y + top, width, height);
        }

        private static (int Start, int Length)? LongestRun(int count, Func<int, bool> matches)
        {
            int bestStart = 0, bestLength = 0, start = 0;
            for (int i = 0; i <= count; i++)
            {
                if (i < count && matches(i))
                {
                    continue;
                }

                if (i - start > bestLength)
                {
                    bestStart = start;
                    bestLength = i - start;
                }

                start = i + 1;
            }

            return bestLength > 0 ? (bestStart, bestLength) : null;
        }

        public static double Distance(Point2d a, Point2d b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        /// <summary>
        /// 2 枚の画面の間で、マップの絵がどれだけ動いたか（cur の絵 ≒ prev の絵を Shift だけずらしたもの）。
        /// 中央のカーソルと地名の札は動かないので、exclude の範囲を滑らかに消してから位相限定相関で測る。
        /// Response は 0〜1 で、小さいほど当てにならない（海など模様の少ない場所）。
        /// </summary>
        public static (Point2d Shift, double Response) MeasureShift(Mat prevGray, Mat curGray, Rect area, Rect exclude)
        {
            using Mat weight = CreateShiftWeight(area, exclude);
            using Mat a = PrepareForShift(prevGray, area, weight);
            using Mat b = PrepareForShift(curGray, area, weight);
            using var noWindow = new Mat();
            Point2d shift = Cv2.PhaseCorrelate(a, b, noWindow, out double response);
            return (shift, double.IsFinite(response) ? response : 0);
        }

        private static Mat CreateShiftWeight(Rect area, Rect exclude)
        {
            var hanning = new Mat();
            Cv2.CreateHanningWindow(hanning, new Size(area.Width, area.Height), MatType.CV_32F);
            using var keep = new Mat(area.Height, area.Width, MatType.CV_32F, Scalar.All(1));
            Rect local = new Rect(exclude.X - area.X, exclude.Y - area.Y, exclude.Width, exclude.Height)
                .Intersect(new Rect(0, 0, area.Width, area.Height));
            if (local.Width > 0 && local.Height > 0)
            {
                keep[local].SetTo(Scalar.All(0));
                Cv2.GaussianBlur(keep, keep, new Size(0, 0), 12);
            }

            Cv2.Multiply(hanning, keep, hanning);
            return hanning;
        }

        private static Mat PrepareForShift(Mat gray, Rect area, Mat weight)
        {
            var image = new Mat();
            using (var region = new Mat(gray, area))
            {
                region.ConvertTo(image, MatType.CV_32F);
            }

            Scalar mean = Cv2.Mean(image);
            Cv2.Subtract(image, mean, image);
            Cv2.Multiply(image, weight, image);
            return image;
        }

        /// <summary>
        /// 照合用に地図の縮小画像を整える。周りを padX, padY だけ広げ、見ていない所（値 0）はざらざらの模様で埋める
        /// （一様な所は照合の一致度が 1 になってしまうので、そこに当たらないようにする）。
        /// </summary>
        public static Mat PrepareOverview(Mat overview, int padX, int padY)
        {
            var padded = new Mat();
            Cv2.CopyMakeBorder(overview, padded, padY, padY, padX, padX, BorderTypes.Constant, Scalar.All(0));
            using var unknown = new Mat();
            Cv2.Compare(padded, Scalar.All(0), unknown, CmpTypes.EQ);
            using var noise = new Mat(padded.Size(), MatType.CV_8UC1);
            var bytes = new byte[padded.Rows * padded.Cols];
            new Random(12345).NextBytes(bytes);
            noise.SetArray(bytes);
            noise.CopyTo(padded, unknown);
            return padded;
        }

        /// <summary>
        /// マップの絵が shift だけ動いたとして、前後の画面の重なる部分がどれだけ一致するか（-1〜1）。
        /// カーソルと地名の札（exclude）はどちらの画面でも除く。重なりが小さすぎれば -1。
        /// </summary>
        public static double OverlapScore(Mat prevGray, Mat curGray, Rect area, Rect exclude, Point2d shift)
        {
            int sx = (int)Math.Round(shift.X);
            int sy = (int)Math.Round(shift.Y);
            Rect before = area.Intersect(new Rect(area.X - sx, area.Y - sy, area.Width, area.Height));
            if (before.Width < 60 || before.Height < 40)
            {
                return -1;
            }

            var after = new Rect(before.X + sx, before.Y + sy, before.Width, before.Height);
            using var mask = new Mat(before.Size, MatType.CV_8UC1, Scalar.All(255));
            foreach (Rect hidden in new[] { exclude, new Rect(exclude.X - sx, exclude.Y - sy, exclude.Width, exclude.Height) })
            {
                Rect local = new Rect(hidden.X - before.X, hidden.Y - before.Y, hidden.Width, hidden.Height)
                    .Intersect(new Rect(0, 0, before.Width, before.Height));
                if (local.Width > 0 && local.Height > 0)
                {
                    mask[local].SetTo(Scalar.All(0));
                }
            }

            using var a = new Mat(prevGray, before);
            using var b = new Mat(curGray, after);
            using var result = new Mat();
            Cv2.MatchTemplate(b, a, result, TemplateMatchModes.CCoeffNormed, mask);
            float value = result.Get<float>(0, 0);
            return float.IsFinite(value) ? Math.Clamp(value, -1, 1) : -1;
        }

        /// <summary>
        /// マップの絵が predicted 付近（±radius）だけ動いたとして、前の画面の一部を後の画面から探す。
        /// 戻り値は見つかった動き（shift）と一致度。探せないときは null。
        /// </summary>
        public static (Point2d Shift, double Score)? MatchAround(Mat prevGray, Mat curGray, Rect area, Rect exclude, Point2d predicted, int radius)
        {
            int px = (int)Math.Round(predicted.X);
            int py = (int)Math.Round(predicted.Y);
            Rect overlap = area.Intersect(new Rect(area.X - px, area.Y - py, area.Width, area.Height));
            var patch = new Rect(overlap.X + radius, overlap.Y + radius, overlap.Width - radius * 2, overlap.Height - radius * 2);
            if (patch.Width < 80 || patch.Height < 60)
            {
                return null;
            }

            Rect window = new Rect(patch.X + px - radius, patch.Y + py - radius, patch.Width + radius * 2, patch.Height + radius * 2)
                .Intersect(area);
            if (window.Width < patch.Width || window.Height < patch.Height)
            {
                return null;
            }

            using var mask = new Mat(patch.Size, MatType.CV_8UC1, Scalar.All(255));
            Rect local = new Rect(exclude.X - patch.X, exclude.Y - patch.Y, exclude.Width, exclude.Height)
                .Intersect(new Rect(0, 0, patch.Width, patch.Height));
            if (local.Width > 0 && local.Height > 0)
            {
                mask[local].SetTo(Scalar.All(0));
            }

            using var template = new Mat(prevGray, patch);
            using var search = new Mat(curGray, window);
            using var result = new Mat();
            Cv2.MatchTemplate(search, template, result, TemplateMatchModes.CCoeffNormed, mask);
            Cv2.PatchNaNs(result, 0);
            Cv2.Threshold(result, result, 1.0, 1.0, ThresholdTypes.Trunc);
            Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
            var shift = new Point2d(window.X + location.X - patch.X, window.Y + location.Y - patch.Y);
            return (shift, double.IsFinite(max) ? max : 0);
        }

        /// <summary>
        /// 縮小した地図画像（overview）の中で、今の画面がどこにあるかを探す。
        /// 戻り値の View は「地図座標 = 画面座標 + View」となる値。Score は 0〜1。
        /// </summary>
        public static (Point2d View, double Score) Localize(
            Mat overview, Mat baseGray, Rect area, Rect exclude, int scale, Point2d? near = null, int nearRadius = 0)
        {
            area = area.Intersect(new Rect(0, 0, baseGray.Width, baseGray.Height));
            var size = new Size(Math.Max(8, area.Width / scale), Math.Max(8, area.Height / scale));
            using var template = new Mat();
            using (var region = new Mat(baseGray, area))
            {
                Cv2.Resize(region, template, size, 0, 0, InterpolationFlags.Area);
            }

            using var mask = new Mat(size, MatType.CV_8UC1, Scalar.All(255));
            Rect local = new Rect(
                    (exclude.X - area.X) / scale, (exclude.Y - area.Y) / scale,
                    (exclude.Width + scale - 1) / scale, (exclude.Height + scale - 1) / scale)
                .Intersect(new Rect(0, 0, size.Width, size.Height));
            if (local.Width > 0 && local.Height > 0)
            {
                mask[local].SetTo(Scalar.All(0));
            }

            // 地図の端より外を見ていても探せるよう、周りを広げてから照合する。
            int padX = size.Width;
            int padY = size.Height;
            using Mat padded = PrepareOverview(overview, padX, padY);
            // near があれば、その View の周り（±nearRadius）だけで探す。
            Rect searchRect = new Rect(0, 0, padded.Width, padded.Height);
            if (near is Point2d predicted)
            {
                int cx = (int)Math.Round((predicted.X + area.X) / scale) + padX;
                int cy = (int)Math.Round((predicted.Y + area.Y) / scale) + padY;
                int r = Math.Max(2, nearRadius / scale);
                searchRect = new Rect(cx - r, cy - r, size.Width + r * 2, size.Height + r * 2).Intersect(searchRect);
                if (searchRect.Width < size.Width || searchRect.Height < size.Height)
                {
                    return (predicted, 0);
                }
            }

            using var searchImage = new Mat(padded, searchRect);
            using var result = new Mat();
            Cv2.MatchTemplate(searchImage, template, result, TemplateMatchModes.CCoeffNormed, mask);
            Cv2.PatchNaNs(result, 0);
            Cv2.Threshold(result, result, 1.0, 1.0, ThresholdTypes.Trunc);
            Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
            location += searchRect.Location;
            var view = new Point2d((location.X - padX) * scale - area.X, (location.Y - padY) * scale - area.Y);
            return (view, double.IsFinite(max) ? max : 0);
        }
    }

    /// <summary>
    /// 走査中の画面をつなぎ合わせて、地図全体の縮小画像を作る。
    /// カーソルと地名の札がある中央は使わない（周りの画面で埋まる）。
    /// </summary>
    public sealed class MapMosaicBuilder : IDisposable
    {
        private readonly List<(Point2d Position, Mat Image, Mat Mask)> _tiles = new();
        private readonly int _scale;

        public MapMosaicBuilder(int scale)
        {
            _scale = Math.Max(1, scale);
        }

        public int Count => _tiles.Count;

        /// <summary>今の画面の area を、地図座標 (view + area の左上) に置く。</summary>
        public void Add(Mat baseGray, Rect area, Rect exclude, Point2d view)
        {
            var size = new Size(area.Width / _scale, area.Height / _scale);
            var image = new Mat();
            using (var region = new Mat(baseGray, area))
            {
                Cv2.Resize(region, image, size, 0, 0, InterpolationFlags.Area);
            }

            var mask = new Mat(size, MatType.CV_8UC1, Scalar.All(255));
            Rect local = new Rect(
                    (exclude.X - area.X) / _scale, (exclude.Y - area.Y) / _scale,
                    (exclude.Width + _scale - 1) / _scale, (exclude.Height + _scale - 1) / _scale)
                .Intersect(new Rect(0, 0, size.Width, size.Height));
            if (local.Width > 0 && local.Height > 0)
            {
                mask[local].SetTo(Scalar.All(0));
            }

            _tiles.Add((new Point2d(view.X + area.X, view.Y + area.Y), image, mask));
        }

        /// <summary>
        /// つなぎ合わせた画像を作る。Origin は画像の左上の地図座標（走査中の座標のまま）、
        /// Width/Height は地図座標での大きさ。
        /// </summary>
        public (Mat Overview, Point2d Origin, int Width, int Height) Build()
        {
            if (_tiles.Count == 0)
            {
                throw new InvalidOperationException("地図の画像がありません。");
            }

            double minX = _tiles.Min(tile => tile.Position.X);
            double minY = _tiles.Min(tile => tile.Position.Y);
            double maxX = _tiles.Max(tile => tile.Position.X + tile.Image.Width * _scale);
            double maxY = _tiles.Max(tile => tile.Position.Y + tile.Image.Height * _scale);
            int width = (int)Math.Ceiling((maxX - minX) / _scale) + 1;
            int height = (int)Math.Ceiling((maxY - minY) / _scale) + 1;
            var overview = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
            foreach ((Point2d position, Mat image, Mat mask) in _tiles)
            {
                int x = (int)Math.Round((position.X - minX) / _scale);
                int y = (int)Math.Round((position.Y - minY) / _scale);
                Rect target = new Rect(x, y, image.Width, image.Height).Intersect(new Rect(0, 0, width, height));
                if (target.Width <= 0 || target.Height <= 0)
                {
                    continue;
                }

                var source = new Rect(target.X - x, target.Y - y, target.Width, target.Height);
                image[source].CopyTo(overview[target], mask[source]);
            }

            return (overview, new Point2d(minX, minY), width * _scale, height * _scale);
        }

        public void Dispose()
        {
            foreach ((_, Mat image, Mat mask) in _tiles)
            {
                image.Dispose();
                mask.Dispose();
            }

            _tiles.Clear();
        }
    }
}
