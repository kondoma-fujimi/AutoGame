using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace AutoGameApprication.Navigation
{
    /// <summary>地図画像のエリア 1 つ（map_reference.json）。</summary>
    public sealed class MapReferenceArea
    {
        public string Name { get; set; } = string.Empty;

        /// <summary>エリアの中の点（地図画像の画素座標 [x, y]）。</summary>
        public List<int[]> Seeds { get; set; } = new();

        /// <summary>地点一覧のエリア名のうち、地図画像ではこのエリアの中にある町など。</summary>
        public List<string> Aliases { get; set; } = new();
    }

    /// <summary>map_reference.json の中身。</summary>
    public sealed class MapReferenceDefinition
    {
        public const string FileName = "map_reference.json";

        public string Image { get; set; } = "map_clickable.png";
        public string FlyPointList { get; set; } = "SVそらをとぶ地点一覧.md";

        /// <summary>アイコンを探さない範囲 [x, y, 幅, 高さ]（ロゴなど）。</summary>
        public List<int[]> IgnoreIconRects { get; set; } = new();
        public List<MapReferenceArea> Areas { get; set; } = new();
    }

    /// <summary>地点一覧（SVそらをとぶ地点一覧.md）の 1 行。</summary>
    public sealed record MapReferencePoint(string Area, string Name, string Kind, string Note);

    /// <summary>
    /// そらをとぶの行き先を決めるための地図画像（VisionTemplates/SV/map_clickable.png）。
    /// ・AreaAt: 画像の白い境界線で区切られた領域から、その点がどのエリアか。
    /// ・Icons: 画像に描かれたそらをとぶアイコン（ポケセンの赤・羽根の青）の位置。クリックした点を合わせるのに使う。
    /// ・Locate: 今のマップ画面が地図画像のどこか（カーソルの位置を地図画像の座標で返す）。
    ///
    /// 「地図画像の 1px がマップ画面（1280x720 基準）の何 px か」は縮尺ごとに決まっているので、
    /// MapNavigationOptions.ReferenceScale に入れておく（縮尺そろえ ZL*4, ZR*2 で約 4.4、ZL*4, ZR で約 2.2）。
    /// </summary>
    public sealed class MapReference : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private readonly Mat _matchImage;
        private readonly int[] _areaIndex;
        private readonly Dictionary<string, Point2d> _areaCenters = new();
        private readonly Dictionary<string, double> _areaRadii = new();
        private readonly List<(string Name, string Area)> _labelNames;
        private readonly Dictionary<string, string> _aliases = new();

        private MapReference(Mat image, MapReferenceDefinition definition, IReadOnlyList<MapReferencePoint> points, Mat? playerIcon)
        {
            Image = image;
            PlayerIcon = playerIcon;
            Definition = definition;
            Points = points;
            foreach (MapReferenceArea area in definition.Areas)
            {
                foreach (string alias in area.Aliases)
                {
                    _aliases[alias] = area.Name;
                }
            }

            _matchImage = PrepareForMatching(image, clean: true);
            _areaIndex = BuildAreaIndex(image, definition.Areas, out List<string> warnings);
            Warnings = warnings;
            ComputeAreaCenters();
            _labelNames = BuildLabelNames();
            Icons = DetectIcons(image)
                .Where(icon => !definition.IgnoreIconRects.Any(rect => rect.Length >= 4 &&
                    icon.Center.X >= rect[0] && icon.Center.Y >= rect[1] && icon.Center.X < rect[0] + rect[2] && icon.Center.Y < rect[1] + rect[3]))
                .ToList();
        }

        /// <summary>地図画像（BGR）。</summary>
        public Mat Image { get; }

        /// <summary>プレイヤーのアイコン（MapIcons/player.png）。無ければ null。</summary>
        public Mat? PlayerIcon { get; }

        public int Width => Image.Width;
        public int Height => Image.Height;

        public MapReferenceDefinition Definition { get; }

        /// <summary>地点一覧（md）の地点。一覧が無ければ空。</summary>
        public IReadOnlyList<MapReferencePoint> Points { get; }

        /// <summary>地図画像に描かれたそらをとぶアイコンの中心（地図画像の座標）。</summary>
        public IReadOnlyList<(Point2d Center, string Kind)> Icons { get; }

        /// <summary>読み込み時に気付いたこと（境界線の上にある Seeds など）。</summary>
        public IReadOnlyList<string> Warnings { get; }

        public IEnumerable<string> AreaNames => Definition.Areas.Select(area => area.Name);

        // ------------------------------------------------------------------
        // 読み込み
        // ------------------------------------------------------------------

        private static readonly object SharedLock = new();
        private static MapReference? _shared;

        /// <summary>
        /// 実行フォルダーの地図画像を 1 回だけ読み込んで使い回す（読み込みに 1 秒ほどかかるため）。
        /// 読み込めなければ null と理由。中身は読むだけなので、複数のスレッドから使ってよい。
        /// </summary>
        public static MapReference? GetShared(out string? error)
        {
            lock (SharedLock)
            {
                error = null;
                return _shared ??= TryLoadDefault(out error);
            }
        }

        /// <summary>実行フォルダーの VisionTemplates/SV から読み込む。無ければ null と理由。</summary>
        public static MapReference? TryLoadDefault(out string? error) =>
            TryLoad(AutoGameApprication.Automation.Vision.ScreenTemplateCatalog.DefaultDirectory, out error);

        public static MapReference? TryLoad(string directory, out string? error)
        {
            try
            {
                error = null;
                return Load(directory);
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                error = ex.Message;
                return null;
            }
        }

        public static MapReference Load(string directory)
        {
            string definitionPath = Path.Combine(directory, MapReferenceDefinition.FileName);
            if (!File.Exists(definitionPath))
            {
                throw new FileNotFoundException($"{definitionPath} がありません。");
            }

            MapReferenceDefinition definition = JsonSerializer.Deserialize<MapReferenceDefinition>(File.ReadAllText(definitionPath), JsonOptions)
                ?? throw new InvalidDataException($"{definitionPath} を読めません。");
            string imagePath = Path.Combine(directory, definition.Image);
            Mat image = Cv2.ImRead(imagePath, ImreadModes.Color);
            if (image.Empty())
            {
                image.Dispose();
                throw new FileNotFoundException($"地図画像 {imagePath} を読み込めません。");
            }

            string listPath = Path.Combine(directory, definition.FlyPointList);
            IReadOnlyList<MapReferencePoint> points = File.Exists(listPath)
                ? ParseFlyPointList(File.ReadAllLines(listPath))
                : Array.Empty<MapReferencePoint>();
            string playerPath = Path.Combine(directory, MapIconTemplate.DirectoryName, MapIconTemplate.PlayerIconName + ".png");
            Mat? playerIcon = File.Exists(playerPath) ? Cv2.ImRead(playerPath, ImreadModes.Color) : null;
            if (playerIcon is not null && playerIcon.Empty())
            {
                playerIcon.Dispose();
                playerIcon = null;
            }

            return new MapReference(image, definition, points, playerIcon);
        }

        /// <summary>
        /// 地点一覧の Markdown の表（| エリア | 地点 | 種類 | 場所の目安 | 確認 |）を読む。
        /// 見出しの行・区切りの行は飛ばす。地点名の「※」や（…）の補足はそのまま残す。
        /// </summary>
        public static List<MapReferencePoint> ParseFlyPointList(IEnumerable<string> lines)
        {
            var points = new List<MapReferencePoint>();
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (!line.StartsWith('|'))
                {
                    continue;
                }

                string[] cells = line.Trim('|').Split('|').Select(cell => cell.Trim()).ToArray();
                if (cells.Length < 3 || cells[0] == "エリア" || Regex.IsMatch(cells[0], "^:?-+:?$"))
                {
                    continue;
                }

                points.Add(new MapReferencePoint(cells[0], cells[1], cells[2], cells.Length > 3 ? cells[3] : string.Empty));
            }

            return points;
        }

        // ------------------------------------------------------------------
        // エリア
        // ------------------------------------------------------------------

        /// <summary>地点一覧のエリア名（町の名前など）を、地図画像のエリア名にする。</summary>
        public string ResolveArea(string name) =>
            _aliases.TryGetValue(name, out string? area) ? area : name;

        /// <summary>地点一覧の地点のうち、地図画像のエリア area にあるもの。</summary>
        public IEnumerable<MapReferencePoint> PointsIn(string area) =>
            Points.Where(point => ResolveArea(point.Area) == area);

        /// <summary>
        /// 地図画像の点 (x, y) のエリア名。境界線の上なら近く（20px 以内）のエリア。分からなければ null。
        /// </summary>
        public string? AreaAt(double x, double y)
        {
            int cx = (int)Math.Round(x);
            int cy = (int)Math.Round(y);
            for (int radius = 0; radius <= 20; radius++)
            {
                for (int dy = -radius; dy <= radius; dy++)
                {
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius)
                        {
                            continue;
                        }

                        int px = cx + dx;
                        int py = cy + dy;
                        if (px < 0 || py < 0 || px >= Width || py >= Height)
                        {
                            continue;
                        }

                        int index = _areaIndex[py * Width + px];
                        if (index > 0)
                        {
                            return Definition.Areas[index - 1].Name;
                        }
                    }
                }
            }

            return null;
        }

        /// <summary>エリアの真ん中（境界線から一番遠い点）。エリアが無ければ null。</summary>
        public Point2d? AreaCenter(string area) =>
            _areaCenters.TryGetValue(ResolveArea(area), out Point2d center) ? center : null;

        /// <summary>エリアの真ん中から一番遠いエリアの点までの距離（地図画像の px）。エリアが無ければ 0。</summary>
        public double AreaRadius(string area) =>
            _areaRadii.TryGetValue(ResolveArea(area), out double radius) ? radius : 0;

        /// <summary>点 (x, y) から radius 以内に、エリア area の画素があるか（境界の近くの文字も受け入れるため）。</summary>
        public bool IsNearArea(double x, double y, string area, double radius)
        {
            int target = Definition.Areas.FindIndex(item => item.Name == ResolveArea(area)) + 1;
            if (target == 0)
            {
                return false;
            }

            int r = (int)Math.Ceiling(radius);
            int cx = (int)Math.Round(x);
            int cy = (int)Math.Round(y);
            for (int dy = -r; dy <= r; dy += 2)
            {
                for (int dx = -r; dx <= r; dx += 2)
                {
                    int px = cx + dx;
                    int py = cy + dy;
                    if (dx * dx + dy * dy > r * r || px < 0 || py < 0 || px >= Width || py >= Height)
                    {
                        continue;
                    }

                    if (_areaIndex[py * Width + px] == target)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// 画面で読んだ文字が、どのエリアの名前（または町の名前などの別名）か。分からなければ null。
        /// 文字認識の読み違いを 1 文字まで許す（4 文字以上の名前のみ）。
        /// </summary>
        public string? MatchLabel(string text)
        {
            string normalized = NormalizeLabel(text);
            if (normalized.Length < 2)
            {
                return null;
            }

            foreach ((string name, string area) in _labelNames)
            {
                if (normalized == name || (name.Length >= 3 && normalized.Contains(name, StringComparison.Ordinal)))
                {
                    return area;
                }
            }

            foreach ((string name, string area) in _labelNames)
            {
                if (name.Length >= 4 && Math.Abs(name.Length - normalized.Length) <= 1 && EditDistance(name, normalized) <= 1)
                {
                    return area;
                }
            }

            return null;
        }

        /// <summary>文字認識の結果をそろえる（全角・半角、空白、「：」以降の方角など）。</summary>
        public static string NormalizeLabel(string text)
        {
            string normalized = text.Normalize(System.Text.NormalizationForm.FormKC);
            var builder = new System.Text.StringBuilder();
            foreach (char c in normalized)
            {
                if (!char.IsWhiteSpace(c))
                {
                    builder.Append(c);
                }
            }

            return builder.ToString();
        }

        private static int EditDistance(string a, string b)
        {
            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++)
            {
                previous[j] = j;
            }

            for (int i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                }

                (previous, current) = (current, previous);
            }

            return previous[b.Length];
        }

        private List<(string Name, string Area)> BuildLabelNames()
        {
            var names = new List<(string Name, string Area)>();
            foreach (MapReferenceArea area in Definition.Areas)
            {
                names.Add((NormalizeLabel(area.Name), area.Name));
                foreach (string alias in area.Aliases)
                {
                    names.Add((NormalizeLabel(alias), area.Name));
                }
            }

            // 長い名前から比べる（「テーブルシティ」より先に「テーブルシティ西門」などを見るため）。
            return names.Where(item => item.Name.Length > 0).OrderByDescending(item => item.Name.Length).ToList();
        }

        /// <summary>
        /// 白い境界線で区切られた領域ごとにエリアを決める。1 つの領域に複数のエリアの Seeds があるとき
        /// （境界線が途切れていてつながっているとき）は、画素ごとに一番近い Seed のエリアにする。
        /// </summary>
        private static int[] BuildAreaIndex(Mat image, IReadOnlyList<MapReferenceArea> areas, out List<string> warnings)
        {
            warnings = new List<string>();
            int width = image.Width;
            int height = image.Height;
            using Mat white = WhiteMask(image);
            using var dilated = new Mat();
            Cv2.Dilate(white, dilated, Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5)));
            using var open = new Mat();
            Cv2.BitwiseNot(dilated, open);
            using var labels = new Mat();
            Cv2.ConnectedComponents(open, labels, PixelConnectivity.Connectivity4, MatType.CV_32S);
            labels.GetArray(out int[] label);

            // 領域ごとの Seeds（エリア番号は 1 から）。
            var seedsByComponent = new Dictionary<int, List<(int Area, int X, int Y)>>();
            for (int i = 0; i < areas.Count; i++)
            {
                foreach (int[] seed in areas[i].Seeds)
                {
                    if (seed.Length < 2 || seed[0] < 0 || seed[1] < 0 || seed[0] >= width || seed[1] >= height)
                    {
                        warnings.Add($"{areas[i].Name} の Seeds [{string.Join(", ", seed)}] が画像の外です。");
                        continue;
                    }

                    int component = label[seed[1] * width + seed[0]];
                    if (component == 0)
                    {
                        warnings.Add($"{areas[i].Name} の Seeds [{seed[0]}, {seed[1]}] が境界線の上にあるので使いません。");
                        continue;
                    }

                    if (!seedsByComponent.TryGetValue(component, out List<(int Area, int X, int Y)>? list))
                    {
                        list = new List<(int Area, int X, int Y)>();
                        seedsByComponent[component] = list;
                    }

                    list.Add((i + 1, seed[0], seed[1]));
                }
            }

            var index = new int[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int component = label[y * width + x];
                    if (component == 0 || !seedsByComponent.TryGetValue(component, out List<(int Area, int X, int Y)>? seeds))
                    {
                        continue;
                    }

                    int best = seeds[0].Area;
                    if (seeds.Count > 1)
                    {
                        long bestDistance = long.MaxValue;
                        foreach ((int area, int sx, int sy) in seeds)
                        {
                            long distance = (long)(sx - x) * (sx - x) + (long)(sy - y) * (sy - y);
                            if (distance < bestDistance)
                            {
                                bestDistance = distance;
                                best = area;
                            }
                        }
                    }

                    index[y * width + x] = best;
                }
            }

            return index;
        }

        private void ComputeAreaCenters()
        {
            for (int i = 0; i < Definition.Areas.Count; i++)
            {
                var pixels = new byte[_areaIndex.Length];
                bool any = false;
                for (int p = 0; p < _areaIndex.Length; p++)
                {
                    if (_areaIndex[p] == i + 1)
                    {
                        pixels[p] = 255;
                        any = true;
                    }
                }

                if (!any)
                {
                    continue;
                }

                using var mask = new Mat(Height, Width, MatType.CV_8UC1);
                mask.SetArray(pixels);
                using var distance = new Mat();
                Cv2.DistanceTransform(mask, distance, DistanceTypes.L2, DistanceTransformMasks.Mask5);
                Cv2.MinMaxLoc(distance, out _, out _, out _, out Point location);
                _areaCenters[Definition.Areas[i].Name] = new Point2d(location.X, location.Y);
                double farthest = 0;
                for (int p = 0; p < pixels.Length; p += 3)
                {
                    if (pixels[p] != 0)
                    {
                        double dx = p % Width - location.X;
                        double dy = p / Width - location.Y;
                        farthest = Math.Max(farthest, dx * dx + dy * dy);
                    }
                }

                _areaRadii[Definition.Areas[i].Name] = Math.Sqrt(farthest);
            }
        }

        /// <summary>白い境界線・文字の縁取り（白に近い灰色）。</summary>
        private static Mat WhiteMask(Mat image)
        {
            Mat[] channels = Cv2.Split(image);
            try
            {
                using var min = new Mat();
                using var max = new Mat();
                Cv2.Min(channels[0], channels[1], min);
                Cv2.Min(min, channels[2], min);
                Cv2.Max(channels[0], channels[1], max);
                Cv2.Max(max, channels[2], max);
                using var spread = new Mat();
                Cv2.Subtract(max, min, spread);
                using var bright = new Mat();
                using var flat = new Mat();
                Cv2.Threshold(min, bright, 195, 255, ThresholdTypes.Binary);
                Cv2.Threshold(spread, flat, 29, 255, ThresholdTypes.BinaryInv);
                var mask = new Mat();
                Cv2.BitwiseAnd(bright, flat, mask);
                return mask;
            }
            finally
            {
                foreach (Mat channel in channels)
                {
                    channel.Dispose();
                }
            }
        }

        // ------------------------------------------------------------------
        // アイコン
        // ------------------------------------------------------------------

        /// <summary>地図画像のそらをとぶアイコン（ポケセン = 赤い四角、羽根 = 青い丸）を色で探す。</summary>
        private static List<(Point2d Center, string Kind)> DetectIcons(Mat image)
        {
            var found = new List<(Point2d Center, string Kind)>();
            Mat[] channels = Cv2.Split(image);
            try
            {
                Mat b = channels[0];
                Mat g = channels[1];
                Mat r = channels[2];
                using Mat red = new Mat();
                using Mat blue = new Mat();
                // 赤: R > 170, G < 90, B < 100 / 青: B > 170, R < 90, 70 < G < 150
                using (Mat t1 = r.GreaterThan(170))
                using (Mat t2 = g.LessThan(90))
                using (Mat t3 = b.LessThan(100))
                using (Mat t12 = new Mat())
                {
                    Cv2.BitwiseAnd(t1, t2, t12);
                    Cv2.BitwiseAnd(t12, t3, red);
                }

                using (Mat t1 = b.GreaterThan(170))
                using (Mat t2 = r.LessThan(90))
                using (Mat t3 = g.GreaterThan(70))
                using (Mat t4 = g.LessThan(150))
                using (Mat t12 = new Mat())
                using (Mat t34 = new Mat())
                {
                    Cv2.BitwiseAnd(t1, t2, t12);
                    Cv2.BitwiseAnd(t3, t4, t34);
                    Cv2.BitwiseAnd(t12, t34, blue);
                }

                AddBlobs(red, "pokecenter", found);
                AddBlobs(blue, "fly", found);
            }
            finally
            {
                foreach (Mat channel in channels)
                {
                    channel.Dispose();
                }
            }

            return found;
        }

        private static void AddBlobs(Mat mask, string kind, List<(Point2d Center, string Kind)> found)
        {
            using var labels = new Mat();
            using var stats = new Mat();
            using var centroids = new Mat();
            int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids, PixelConnectivity.Connectivity8, MatType.CV_32S);
            var blobs = new List<Point2d>();
            for (int i = 1; i < count; i++)
            {
                int w = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
                int h = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
                int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
                if (area < 12 || w > 16 || h > 16)
                {
                    continue;
                }

                blobs.Add(new Point2d(centroids.At<double>(i, 0), centroids.At<double>(i, 1)));
            }

            // 1 つのアイコンが白い模様で割れて複数になったものはまとめる。
            var merged = new List<List<Point2d>>();
            foreach (Point2d blob in blobs)
            {
                List<Point2d>? group = merged.FirstOrDefault(g => Math.Abs(g[0].X - blob.X) <= 10 && Math.Abs(g[0].Y - blob.Y) <= 10);
                if (group is null)
                {
                    merged.Add(new List<Point2d> { blob });
                }
                else
                {
                    group.Add(blob);
                }
            }

            foreach (List<Point2d> group in merged)
            {
                found.Add((new Point2d(group.Average(p => p.X), group.Average(p => p.Y)), kind));
            }
        }

        /// <summary>点 p から radius 以内で一番近い、地図画像のアイコン。無ければ null。</summary>
        public (Point2d Center, string Kind)? NearestIcon(Point2d p, double radius) =>
            Icons.Where(icon => MapVision.Distance(icon.Center, p) <= radius)
                .OrderBy(icon => MapVision.Distance(icon.Center, p))
                .Select(icon => ((Point2d Center, string Kind)?)icon)
                .FirstOrDefault();

        // ------------------------------------------------------------------
        // 今のマップ画面が地図画像のどこか
        // ------------------------------------------------------------------

        /// <summary>
        /// 今のマップ画面（1280x720 の BGR）のカーソルが、地図画像のどこにあるか。
        /// マップの絵を ReferenceScale 分の 1 に縮めて地図画像の中から探す（倍率は ±ReferenceScaleTolerance の範囲で一番合うもの）。
        /// near を渡すと、その周り radius（地図画像の px）だけを探す。fixedScale を渡すとその倍率だけで探す。
        /// baseScaleOverride を渡すと ReferenceScale の代わりにその倍率の前後を探す（仕上げの拡大の後など）。
        /// アイコン・カーソル・地名の札など、地図画像に無いものは比べない。
        /// </summary>
        public MapReferenceMatch Locate(
            Mat baseBgr, MapNavigationOptions options, Point2d? near = null, double radius = 0, double? fixedScale = null, double? baseScaleOverride = null)
        {
            var area = new Rect(options.ShiftX, options.ShiftY, options.ShiftWidth, options.ShiftHeight);
            var cursor = new Point2d(options.CursorX, options.CursorY);
            var exclude = new Rect(
                options.CursorX - options.CursorExcludeWidth / 2, options.CursorY - options.CursorExcludeHeight * 2 / 3,
                options.CursorExcludeWidth, options.CursorExcludeHeight);
            double baseScale = baseScaleOverride ?? (options.ReferenceScale > 0 ? options.ReferenceScale : 4.4);
            double tolerance = Math.Clamp(options.ReferenceScaleTolerance, 0, 0.3);
            var scales = new List<double> { fixedScale ?? baseScale };
            for (double step = 0.02; fixedScale is null && step <= tolerance + 1e-9; step += 0.02)
            {
                scales.Add(baseScale * (1 + step));
                scales.Add(baseScale * (1 - step));
            }

            using var region = new Mat(baseBgr, area);
            MapReferenceMatch best = new(new Point2d(), 0, baseScale, 0);
            foreach (double scale in scales)
            {
                MapReferenceMatch? match = LocateAtScale(region, area, cursor, exclude, scale, near, radius);
                if (match is { } found && found.Score > best.Score)
                {
                    best = found;
                }
            }

            return best;
        }

        private MapReferenceMatch? LocateAtScale(Mat region, Rect area, Point2d cursor, Rect exclude, double scale, Point2d? near, double radius)
        {
            var size = new Size((int)Math.Round(region.Width / scale), (int)Math.Round(region.Height / scale));
            if (size.Width < 16 || size.Height < 16 || size.Width >= Width || size.Height >= Height)
            {
                return null;
            }

            using var small = new Mat();
            Cv2.Resize(region, small, size, 0, 0, InterpolationFlags.Area);
            using Mat template = PrepareForMatching(small, clean: false);
            using Mat mask = OverlayMask(small);
            // カーソルと地名の札の辺り。
            var hole = new Rect(
                (int)((exclude.X - area.X) / scale), (int)((exclude.Y - area.Y) / scale),
                (int)Math.Ceiling(exclude.Width / scale), (int)Math.Ceiling(exclude.Height / scale))
                .Intersect(new Rect(0, 0, size.Width, size.Height));
            if (hole.Width > 0 && hole.Height > 0)
            {
                mask[hole].SetTo(Scalar.All(0));
            }

            if (Cv2.CountNonZero(mask) < size.Width * size.Height / 4)
            {
                // ほとんどアイコンや札で隠れている。
                return null;
            }

            // カーソルが、縮めたマップの絵のどこにあるか。
            var cursorInTemplate = new Point2d((cursor.X - area.X) / scale, (cursor.Y - area.Y) / scale);
            var search = new Rect(0, 0, Width, Height);
            if (near is Point2d center && radius > 0)
            {
                int left = (int)Math.Floor(center.X - cursorInTemplate.X - radius);
                int top = (int)Math.Floor(center.Y - cursorInTemplate.Y - radius);
                search = new Rect(left, top, size.Width + (int)Math.Ceiling(radius * 2) + 1, size.Height + (int)Math.Ceiling(radius * 2) + 1)
                    .Intersect(new Rect(0, 0, Width, Height));
                if (search.Width <= size.Width || search.Height <= size.Height)
                {
                    return null;
                }
            }

            using var image = new Mat(_matchImage, search);
            using var result = new Mat();
            Cv2.MatchTemplate(image, template, result, TemplateMatchModes.CCoeffNormed, mask);
            // マスク付きの相関は、模様の無い所で計算が崩れて 1 を超える値や NaN が出るので、0 にしておく。
            Cv2.PatchNaNs(result, 0);
            using (Mat invalid = result.GreaterThan(1.0001))
            {
                result.SetTo(Scalar.All(0), invalid);
            }

            Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
            if (!double.IsFinite(max) || max <= 0)
            {
                return null;
            }

            // 2 番目に良い場所（1 番から 25px 以上離れた所）との差。似た場所が多いと小さくなる。
            using (Mat suppressed = result.Clone())
            {
                Cv2.Circle(suppressed, location, 25, Scalar.All(0), -1);
                Cv2.MinMaxLoc(suppressed, out _, out double second);
                var position = new Point2d(search.X + location.X + cursorInTemplate.X, search.Y + location.Y + cursorInTemplate.Y);
                return new MapReferenceMatch(position, max, scale, max - Math.Max(0, second));
            }
        }

        /// <summary>照合用の画像。地図画像は白い境界線・地名の文字を周りの色で塗りつぶしてから、少しぼかす。</summary>
        private static Mat PrepareForMatching(Mat bgr, bool clean)
        {
            var blurred = new Mat();
            if (!clean)
            {
                Cv2.GaussianBlur(bgr, blurred, new Size(0, 0), 1.2);
                return blurred;
            }

            using Mat white = WhiteMask(bgr);
            using var gray = new Mat();
            Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
            using Mat dark = gray.LessThan(70);
            using var mask = new Mat();
            Cv2.BitwiseOr(white, dark, mask);
            Cv2.Dilate(mask, mask, Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3)));
            using var inpainted = new Mat();
            Cv2.Inpaint(bgr, mask, inpainted, 5, InpaintTypes.Telea);
            Cv2.GaussianBlur(inpainted, blurred, new Size(0, 0), 1.2);
            return blurred;
        }

        /// <summary>マップ画面のうち地図画像に無いもの（色の濃いアイコン、白い札）を 0 にしたマスク。</summary>
        private static Mat OverlayMask(Mat bgr)
        {
            using var hsv = new Mat();
            Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
            Mat[] channels = Cv2.Split(hsv);
            try
            {
                using Mat saturated = channels[1].GreaterThan(150);
                using Mat bright = channels[2].GreaterThan(220);
                using Mat pale = channels[1].LessThan(40);
                using var label = new Mat();
                Cv2.BitwiseAnd(bright, pale, label);
                using var overlay = new Mat();
                Cv2.BitwiseOr(saturated, label, overlay);
                var mask = new Mat();
                Cv2.BitwiseNot(overlay, mask);
                return mask;
            }
            finally
            {
                foreach (Mat channel in channels)
                {
                    channel.Dispose();
                }
            }
        }

        // ------------------------------------------------------------------
        // 全体図（一番縮小したマップ）でプレイヤーの現在地を探す
        // ------------------------------------------------------------------

        /// <summary>
        /// 一番縮小したマップ（島全体が見える）で、地図画像がどこに・何倍で映っているか。
        /// 地図画像の点 p は画面の Offset + p × Scale に映る。
        /// </summary>
        public (Point2d Offset, double Scale, double Score) LocateOverview(Mat baseBgr, Rect area, double minScale = 0.35, double maxScale = 0.56)
        {
            area = area.Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
            using var region = new Mat(baseBgr, area);
            using var blurred = new Mat();
            Cv2.GaussianBlur(region, blurred, new Size(0, 0), 1.0);
            (Point2d Offset, double Scale, double Score) best = (new Point2d(), 0, 0);
            for (double scale = minScale; scale <= maxScale + 1e-9; scale += 0.005)
            {
                var size = new Size((int)Math.Round(Width * scale), (int)Math.Round(Height * scale));
                if (size.Width >= area.Width || size.Height >= area.Height)
                {
                    break;
                }

                using var small = new Mat();
                Cv2.Resize(_matchImage, small, size, 0, 0, InterpolationFlags.Area);
                using var result = new Mat();
                Cv2.MatchTemplate(blurred, small, result, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
                if (double.IsFinite(max) && max > best.Score)
                {
                    best = (new Point2d(area.X + location.X, area.Y + location.Y), scale, max);
                }
            }

            return best;
        }

        /// <summary>
        /// 画面の area の中でプレイヤーのアイコンを探す（大きさは 0.8〜1.6 倍まで試す）。中心と一致度。アイコンが無ければ null。
        /// </summary>
        public (Point2d Center, double Score)? FindPlayer(Mat baseBgr, Rect area)
        {
            if (PlayerIcon is null)
            {
                return null;
            }

            area = area.Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
            using var region = new Mat(baseBgr, area);
            (Point2d Center, double Score)? best = null;
            for (double scale = 0.8; scale <= 1.6 + 1e-9; scale += 0.05)
            {
                using var icon = new Mat();
                Cv2.Resize(PlayerIcon, icon, new Size(), scale, scale, InterpolationFlags.Linear);
                if (icon.Width >= region.Width || icon.Height >= region.Height)
                {
                    continue;
                }

                using var result = new Mat();
                Cv2.MatchTemplate(region, icon, result, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
                if (double.IsFinite(max) && (best is null || max > best.Value.Score))
                {
                    best = (new Point2d(area.X + location.X + icon.Width / 2.0, area.Y + location.Y + icon.Height / 2.0), max);
                }
            }

            return best;
        }

        // ------------------------------------------------------------------
        // 確認用の画像
        // ------------------------------------------------------------------

        /// <summary>エリアを色分けし、エリア名の代わりに番号、アイコン、印（marks）を描いた確認用の画像。</summary>
        public Mat RenderAreas(IEnumerable<(Point2d Point, string Label)>? marks = null)
        {
            var image = Image.Clone();
            var random = new Random(5);
            var colors = Definition.Areas.Select(_ => new Vec3b((byte)random.Next(40, 255), (byte)random.Next(40, 255), (byte)random.Next(40, 255))).ToArray();
            var indexer = image.GetGenericIndexer<Vec3b>();
            for (int p = 0; p < _areaIndex.Length; p++)
            {
                int area = _areaIndex[p];
                if (area == 0)
                {
                    continue;
                }

                int y = p / Width;
                int x = p % Width;
                Vec3b original = indexer[y, x];
                Vec3b color = colors[area - 1];
                indexer[y, x] = new Vec3b(
                    (byte)(original.Item0 * 0.45 + color.Item0 * 0.55),
                    (byte)(original.Item1 * 0.45 + color.Item1 * 0.55),
                    (byte)(original.Item2 * 0.45 + color.Item2 * 0.55));
            }

            for (int i = 0; i < Definition.Areas.Count; i++)
            {
                foreach (int[] seed in Definition.Areas[i].Seeds.Where(seed => seed.Length >= 2))
                {
                    Cv2.DrawMarker(image, new Point(seed[0], seed[1]), Scalar.Black, MarkerTypes.Cross, 10, 2);
                }

                if (_areaCenters.TryGetValue(Definition.Areas[i].Name, out Point2d center))
                {
                    var at = new Point((int)center.X - 8, (int)center.Y + 6);
                    Cv2.PutText(image, (i + 1).ToString(), at, HersheyFonts.HersheySimplex, 0.6, Scalar.White, 4);
                    Cv2.PutText(image, (i + 1).ToString(), at, HersheyFonts.HersheySimplex, 0.6, Scalar.Black, 2);
                }
            }

            foreach ((Point2d center, string kind) in Icons)
            {
                Cv2.Circle(image, new Point((int)center.X, (int)center.Y), 7, kind == "fly" ? new Scalar(255, 0, 255) : new Scalar(0, 255, 255), 2);
            }

            foreach ((Point2d point, string label) in marks ?? Enumerable.Empty<(Point2d, string)>())
            {
                var at = new Point((int)point.X, (int)point.Y);
                Cv2.Circle(image, at, 9, new Scalar(0, 0, 255), 3);
                Cv2.PutText(image, label, at + new Point(10, -8), HersheyFonts.HersheySimplex, 0.5, Scalar.White, 3);
                Cv2.PutText(image, label, at + new Point(10, -8), HersheyFonts.HersheySimplex, 0.5, new Scalar(0, 0, 200), 1);
            }

            return image;
        }

        public void Dispose()
        {
            PlayerIcon?.Dispose();
            Image.Dispose();
            _matchImage.Dispose();
        }
    }

    /// <summary>
    /// 今のマップ画面が地図画像のどこかを探した結果。Cursor はカーソルの地図画像での座標、Scale は合った倍率、
    /// Margin は 2 番目に良い場所との一致度の差（小さいと似た場所と取り違えているかもしれない）。
    /// </summary>
    public readonly record struct MapReferenceMatch(Point2d Cursor, double Score, double Scale, double Margin);
}
