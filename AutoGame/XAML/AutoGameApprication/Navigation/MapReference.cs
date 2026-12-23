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

        /// <summary>アイコンを探さない範囲 [x, y, 幅, 高さ]（ロゴ、人物の顔の中など）。</summary>
        public List<int[]> IgnoreIconRects { get; set; } = new();

        /// <summary>色では見つからないアイコン（人物の顔や文字に半分隠れたもの）。手で足す。</summary>
        public List<MapReferenceIcon> ExtraIcons { get; set; } = new();
        public List<MapReferenceArea> Areas { get; set; } = new();
    }

    /// <summary>地図画像のアイコン 1 つ（map_reference.json の ExtraIcons）。Kind は pokecenter か fly。</summary>
    public sealed class MapReferenceIcon
    {
        public double X { get; set; }
        public double Y { get; set; }
        public string Kind { get; set; } = "pokecenter";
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

        // ルート探し用の格子（GridCell px ごと）。1 = 陸、CraterCost = 大穴（模様が繰り返しで位置が合わせにくい）、WaterCost = 海・湖・川。
        private const int GridCell = 4;
        private const int WaterCost = 25;
        private const int CraterCost = 4;
        private readonly byte[] _cost;
        private readonly int _gridWidth;
        private readonly int _gridHeight;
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
            _cost = BuildCostGrid(_matchImage, out _gridWidth, out _gridHeight);
            _areaIndex = BuildAreaIndex(image, definition.Areas, out List<string> warnings);
            Warnings = warnings;
            ComputeAreaCenters();
            _labelNames = BuildLabelNames();
            Icons = DetectIcons(image)
                .Where(icon => !definition.IgnoreIconRects.Any(rect => rect.Length >= 4 &&
                    icon.Center.X >= rect[0] && icon.Center.Y >= rect[1] && icon.Center.X < rect[0] + rect[2] && icon.Center.Y < rect[1] + rect[3]))
                .Concat(definition.ExtraIcons.Select(icon => (new Point2d(icon.X, icon.Y), icon.Kind)))
                .ToList();

            // アイコン（羽根は青いので海に見える）は陸の上にあるので、アイコンの周りは海として扱わない。
            foreach ((Point2d center, _) in Icons)
            {
                for (int gy = (int)((center.Y - 10) / GridCell); gy <= (int)((center.Y + 10) / GridCell); gy++)
                {
                    for (int gx = (int)((center.X - 10) / GridCell); gx <= (int)((center.X + 10) / GridCell); gx++)
                    {
                        if (gx >= 0 && gy >= 0 && gx < _gridWidth && gy < _gridHeight && _cost[gy * _gridWidth + gx] >= WaterCost)
                        {
                            _cost[gy * _gridWidth + gx] = 1;
                        }
                    }
                }
            }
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

        /// <summary>
        /// 地図画像の位置が無い目的地の名前（例: ベイクタウン、南6番エリア）から、地図画像での位置を見積もる。
        /// 名前がエリア名か町の名前（Aliases）なら、そのエリアの中心に一番近いアイコン（ポケセンの地点ならポケセン）を返す。
        /// </summary>
        public (Point2d Position, string Area)? GuessPosition(string name)
        {
            string trimmed = name.Trim();
            string area = ResolveArea(trimmed);
            if (AreaCenter(area) is not Point2d center)
            {
                return null;
            }

            bool pokecenter = Points.Any(point => NormalizeLabel(point.Name).StartsWith(NormalizeLabel(trimmed), StringComparison.Ordinal) && point.Kind == "ポケセン");
            var candidates = Icons.Where(icon => AreaAt(icon.Center.X, icon.Center.Y) == area).ToList();
            var preferred = candidates.Where(icon => icon.Kind == "pokecenter").ToList();
            var pool = pokecenter && preferred.Count > 0 ? preferred : candidates;
            if (pool.Count == 0)
            {
                return null;
            }

            Point2d best = pool.OrderBy(icon => MapVision.Distance(icon.Center, center)).First().Center;
            return (best, area);
        }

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
        /// <summary>
        /// 札で読んだ名前と目的地の名前が同じか。※・かっこ・空白の違い、どちらかがもう一方を含む（3 文字以上）、
        /// 読み違い 1 文字（5 文字以上のとき）は同じとみなす。
        /// </summary>
        public static bool NamesMatch(string read, string name)
        {
            static string Clean(string text) => new(NormalizeLabel(text)
                .Where(c => c is not ('※' or '(' or ')' or '（' or '）' or '「' or '」' or '[' or ']' or ' ' or '　' or '・'))
                .ToArray());

            string a = Clean(read);
            string b = Clean(name);
            if (a.Length < 2 || b.Length < 2)
            {
                return false;
            }

            // 「テーブルシティ：南」と「テーブルシティ：西」のように、コロンの後ろが違うものは別の地点。
            int colonA = a.IndexOf(':');
            int colonB = b.IndexOf(':');
            if (colonA >= 0 && colonB >= 0 && a[(colonA + 1)..] != b[(colonB + 1)..])
            {
                return false;
            }

            if (a == b || (Math.Min(a.Length, b.Length) >= 3 && (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal))))
            {
                return true;
            }

            // 文字認識の読み違い: 5 文字以上なら 1 文字まで。
            return Math.Min(a.Length, b.Length) >= 5 && Math.Abs(a.Length - b.Length) <= 1 && EditDistance(a, b) <= 1;
        }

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
                // 赤: R > 150, G < 110, B < 120, R - G > 70 / 青: B > 160, R < 100, 60 < G < 160, B - R > 90
                using (Mat rg = new Mat())
                using (Mat br = new Mat())
                {
                    Cv2.Subtract(r, g, rg);
                    Cv2.Subtract(b, r, br);
                    using Mat t1 = r.GreaterThan(150);
                    using Mat t2 = g.LessThan(110);
                    using Mat t3 = b.LessThan(120);
                    using Mat t4 = rg.GreaterThan(70);
                    Cv2.BitwiseAnd(t1, t2, red);
                    Cv2.BitwiseAnd(red, t3, red);
                    Cv2.BitwiseAnd(red, t4, red);

                    using Mat u1 = b.GreaterThan(160);
                    using Mat u2 = r.LessThan(100);
                    using Mat u3 = g.GreaterThan(60);
                    using Mat u4 = g.LessThan(160);
                    using Mat u5 = br.GreaterThan(90);
                    Cv2.BitwiseAnd(u1, u2, blue);
                    Cv2.BitwiseAnd(blue, u3, blue);
                    Cv2.BitwiseAnd(blue, u4, blue);
                    Cv2.BitwiseAnd(blue, u5, blue);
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
                if (area < 8 || w > 16 || h > 16)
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
        // 陸・海とルート
        // ------------------------------------------------------------------

        /// <summary>海・湖・川の上か（地図画像の色で判定）。</summary>
        public bool IsWater(double x, double y)
        {
            int gx = (int)(x / GridCell);
            int gy = (int)(y / GridCell);
            return gx < 0 || gy < 0 || gx >= _gridWidth || gy >= _gridHeight || _cost[gy * _gridWidth + gx] >= WaterCost;
        }

        /// <summary>点 p から一番近い陸の点（radius 以内に無ければ p のまま）。</summary>
        public Point2d NearestLand(Point2d p, double radius = 200)
        {
            if (!IsWater(p.X, p.Y))
            {
                return p;
            }

            for (double r = GridCell; r <= radius; r += GridCell)
            {
                Point2d? best = null;
                double bestDistance = double.MaxValue;
                for (double angle = 0; angle < 360; angle += 10)
                {
                    var q = new Point2d(p.X + r * Math.Cos(angle * Math.PI / 180), p.Y + r * Math.Sin(angle * Math.PI / 180));
                    if (!IsWater(q.X, q.Y) && r < bestDistance)
                    {
                        best = q;
                        bestDistance = r;
                    }
                }

                if (best is Point2d found)
                {
                    return found;
                }
            }

            return p;
        }

        /// <summary>
        /// from から to まで、なるべく陸の上を通るルート（地図画像の座標の折れ線、from は含まず to で終わる）。
        /// 海・湖・川は大回りより高くつくようにしてあり、どうしても渡る必要があるときだけ渡る。
        /// まっすぐ陸だけを通れる所は 1 本の線にまとめる。
        /// </summary>
        public List<Point2d> PlanRoute(Point2d from, Point2d to)
        {
            int Cell(Point2d p) =>
                Math.Clamp((int)(p.Y / GridCell), 0, _gridHeight - 1) * _gridWidth + Math.Clamp((int)(p.X / GridCell), 0, _gridWidth - 1);

            int start = Cell(from);
            int goal = Cell(to);
            int count = _gridWidth * _gridHeight;
            var distance = new double[count];
            var previous = new int[count];
            Array.Fill(distance, double.MaxValue);
            Array.Fill(previous, -1);
            distance[start] = 0;
            var queue = new PriorityQueue<int, double>();
            int gx0 = goal % _gridWidth;
            int gy0 = goal / _gridWidth;
            double Heuristic(int cell) => Math.Sqrt(Math.Pow(cell % _gridWidth - gx0, 2) + Math.Pow(cell / _gridWidth - gy0, 2));
            queue.Enqueue(start, Heuristic(start));
            var closed = new bool[count];
            int[] dx = { 1, -1, 0, 0, 1, 1, -1, -1 };
            int[] dy = { 0, 0, 1, -1, 1, -1, 1, -1 };
            while (queue.TryDequeue(out int cell, out _))
            {
                if (closed[cell])
                {
                    continue;
                }

                closed[cell] = true;
                if (cell == goal)
                {
                    break;
                }

                int cx = cell % _gridWidth;
                int cy = cell / _gridWidth;
                for (int k = 0; k < 8; k++)
                {
                    int nx = cx + dx[k];
                    int ny = cy + dy[k];
                    if (nx < 0 || ny < 0 || nx >= _gridWidth || ny >= _gridHeight)
                    {
                        continue;
                    }

                    int next = ny * _gridWidth + nx;
                    double step = (k < 4 ? 1.0 : 1.4142) * _cost[next];
                    if (distance[cell] + step < distance[next])
                    {
                        distance[next] = distance[cell] + step;
                        previous[next] = cell;
                        queue.Enqueue(next, distance[next] + Heuristic(next));
                    }
                }
            }

            var cells = new List<int>();
            for (int cell = goal; cell != -1 && cell != start; cell = previous[cell])
            {
                cells.Add(cell);
            }

            cells.Reverse();
            Point2d Center(int cell) => new((cell % _gridWidth + 0.5) * GridCell, (cell / _gridWidth + 0.5) * GridCell);

            // まっすぐ行ける所（間に海や大穴の無い所）はまとめる。
            var route = new List<Point2d>();
            Point2d anchor = from;
            int index = 0;
            while (index < cells.Count)
            {
                int farthest = index;
                for (int j = index; j < cells.Count; j++)
                {
                    if (StraightOnLand(anchor, Center(cells[j])))
                    {
                        farthest = j;
                    }
                }

                Point2d waypoint = Center(cells[farthest]);
                route.Add(waypoint);
                anchor = waypoint;
                index = farthest + 1;
            }

            if (route.Count == 0 || MapVision.Distance(route[^1], to) > 0.5)
            {
                if (route.Count > 0)
                {
                    route.RemoveAt(route.Count - 1);
                }

                route.Add(to);
            }

            return route;
        }

        /// <summary>ルートが通るエリアの順番（同じエリアが続くところはまとめる）。</summary>
        public List<string> AreasAlong(Point2d from, IReadOnlyList<Point2d> route)
        {
            var areas = new List<string>();
            Point2d previous = from;
            foreach (Point2d point in route)
            {
                double length = MapVision.Distance(previous, point);
                for (double t = 0; t <= length; t += 3)
                {
                    Point2d p = previous + (point - previous) * (length <= 0 ? 0 : t / length);
                    if (AreaAt(p.X, p.Y) is string area && (areas.Count == 0 || areas[^1] != area))
                    {
                        areas.Add(area);
                    }
                }

                previous = point;
            }

            return areas;
        }

        private bool StraightOnLand(Point2d a, Point2d b)
        {
            double length = MapVision.Distance(a, b);
            byte startCost = _cost[Math.Clamp((int)(a.Y / GridCell), 0, _gridHeight - 1) * _gridWidth + Math.Clamp((int)(a.X / GridCell), 0, _gridWidth - 1)];
            for (double t = 0; t <= length; t += GridCell / 2.0)
            {
                Point2d p = a + (b - a) * (length <= 0 ? 0 : t / length);
                int gx = Math.Clamp((int)(p.X / GridCell), 0, _gridWidth - 1);
                int gy = Math.Clamp((int)(p.Y / GridCell), 0, _gridHeight - 1);
                // 出発点が海の上なら、海の上を通る線もよい（陸へ戻る途中）。それ以外は陸だけ。
                byte cost = _cost[gy * _gridWidth + gx];
                if (cost > 1 && cost > startCost)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>地図画像の色から、格子ごとの通りにくさを決める。</summary>
        private static byte[] BuildCostGrid(Mat clean, out int width, out int height)
        {
            width = (clean.Width + GridCell - 1) / GridCell;
            height = (clean.Height + GridCell - 1) / GridCell;
            using var hsv = new Mat();
            Cv2.CvtColor(clean, hsv, ColorConversionCodes.BGR2HSV);
            var indexer = hsv.GetGenericIndexer<Vec3b>();
            var cost = new byte[width * height];
            for (int gy = 0; gy < height; gy++)
            {
                for (int gx = 0; gx < width; gx++)
                {
                    int water = 0;
                    int crater = 0;
                    int total = 0;
                    for (int y = gy * GridCell; y < Math.Min(clean.Height, (gy + 1) * GridCell); y++)
                    {
                        for (int x = gx * GridCell; x < Math.Min(clean.Width, (gx + 1) * GridCell); x++)
                        {
                            Vec3b c = indexer[y, x];
                            total++;
                            // 海・湖・川: 青緑（色相 82〜108）で、色が濃く、明るすぎない。雪（薄い水色）は含めない。
                            if (c.Item0 >= 82 && c.Item0 <= 108 && c.Item1 > 70 && c.Item2 < 215)
                            {
                                water++;
                            }
                            else if (c.Item1 < 60 && c.Item2 < 130)
                            {
                                crater++;
                            }
                        }
                    }

                    cost[gy * width + gx] = (byte)(water * 2 > total ? WaterCost : crater * 2 > total ? CraterCost : 1);
                }
            }

            return cost;
        }

        // ------------------------------------------------------------------
        // 画面のアイコンの並びから位置を探す
        // ------------------------------------------------------------------

        /// <summary>
        /// 画面に見えるそらをとぶアイコン（ポケセン・羽根）の並びを、地図画像のアイコンの並びと重ねて、カーソルの位置を探す。
        /// アイコン 1 つを地図画像のアイコン 1 つに当てはめる仮定ごとに、ほかのアイコンが地図画像のアイコンにいくつ重なるかを数え、
        /// 一番多く重なる仮定を選ぶ（near を渡すとその周り radius の仮定だけ）。重なりが minInliers 未満なら null。
        /// 戻り値の Score は重なった割合、Margin は 2 番目の仮定との重なりの数の差。
        /// </summary>
        public MapReferenceMatch? LocateByIcons(
            IReadOnlyList<DetectedIcon> screenIcons, Point2d cursor, double scale, double scaleTolerance,
            Point2d? near = null, double radius = 0, int minInliers = 3, double tolerance = 4)
        {
            if (screenIcons.Count < Math.Max(2, minInliers))
            {
                return null;
            }

            (Point2d Cursor, int Inliers, double Residual, double Scale)? best = null;
            int second = 0;
            var scales = new List<double> { scale };
            for (double step = 0.02; step <= scaleTolerance + 1e-9; step += 0.02)
            {
                scales.Add(scale * (1 + step));
                scales.Add(scale * (1 - step));
            }

            foreach (double s in scales)
            {
                foreach (DetectedIcon a in screenIcons)
                {
                    Point2d offsetA = (a.Center - cursor) * (1 / s);
                    foreach ((Point2d refCenter, string kind) in Icons)
                    {
                        if (kind != a.Kind)
                        {
                            continue;
                        }

                        Point2d candidate = refCenter - offsetA;
                        if (near is Point2d prior && MapVision.Distance(candidate, prior) > radius)
                        {
                            continue;
                        }

                        int inliers = 0;
                        double residual = 0;
                        foreach (DetectedIcon b in screenIcons)
                        {
                            Point2d predicted = candidate + (b.Center - cursor) * (1 / s);
                            double nearest = double.MaxValue;
                            foreach ((Point2d other, string otherKind) in Icons)
                            {
                                if (otherKind == b.Kind)
                                {
                                    nearest = Math.Min(nearest, MapVision.Distance(other, predicted));
                                }
                            }

                            if (nearest <= tolerance)
                            {
                                inliers++;
                                residual += nearest;
                            }
                        }

                        if (best is null || inliers > best.Value.Inliers || (inliers == best.Value.Inliers && residual < best.Value.Residual))
                        {
                            if (best is { } previousBest && MapVision.Distance(previousBest.Cursor, candidate) > 15)
                            {
                                second = Math.Max(second, previousBest.Inliers);
                            }

                            best = (candidate, inliers, residual, s);
                        }
                        else if (MapVision.Distance(best.Value.Cursor, candidate) > 15)
                        {
                            second = Math.Max(second, inliers);
                        }
                    }
                }
            }

            if (best is not { } found || found.Inliers < minInliers || found.Inliers <= second)
            {
                return null;
            }

            // 重なったアイコンの平均で位置を直す。
            var corrections = new List<Point2d>();
            foreach (DetectedIcon b in screenIcons)
            {
                Point2d predicted = found.Cursor + (b.Center - cursor) * (1 / found.Scale);
                var match = NearestIcon(predicted, tolerance);
                if (match is { } m && m.Kind == b.Kind)
                {
                    corrections.Add(m.Center - predicted);
                }
            }

            Point2d refined = found.Cursor;
            if (corrections.Count > 0)
            {
                refined += new Point2d(corrections.Average(c => c.X), corrections.Average(c => c.Y));
            }

            return new MapReferenceMatch(refined, (double)found.Inliers / screenIcons.Count, found.Scale, found.Inliers - second);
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
