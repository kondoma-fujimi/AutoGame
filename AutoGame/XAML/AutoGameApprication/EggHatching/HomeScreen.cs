using System.IO;
using System.Text;
using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    /// <summary>
    /// 本体のホーム画面・ユーザー選びと、ポケモン HOME の画面の見分け方（座標は 1280x720 基準）。
    /// 値は 2027-01-01 に実機の画面（HOME 4.1.0）を測ったもの。
    /// </summary>
    internal static class HomeScreen
    {
        public static readonly Rect SoftwareName = new(60, 146, 640, 42);
        public static readonly Rect CloseConfirm = new(560, 280, 620, 250);
        public static readonly Rect WhoPlays = new(80, 334, 280, 34);
        public static readonly Rect PushButton = new(510, 572, 260, 48);
        public static readonly Rect MainMenu = new(80, 12, 200, 36);
        public static readonly Rect ChooseGame = new(371, 73, 539, 36);
        public static readonly Rect ChosenGame = new(180, 174, 320, 40);
        public static readonly Rect Message = new(160, 575, 800, 125);
        public static readonly Rect LeftBoxNumber = new(92, 512, 110, 38);
        public static readonly Rect RightBoxNumber = new(1084, 512, 92, 38);
        public static readonly Rect ListTitle = new(80, 12, 200, 36);
        public static readonly Rect ListCount = new(427, 69, 440, 44);
        public static readonly Rect NoMatch = new(410, 290, 470, 44);
        public static readonly Rect FilterTitle = new(930, 69, 200, 36);
        public static readonly Rect WhereIs = new(815, 520, 150, 40);
        public static readonly Rect BottomName = new(72, 569, 180, 38);
        public static readonly Rect BackHint = new(160, 686, 110, 32);
        public static readonly Rect GameTitle = new(790, 480, 310, 56);
        private static readonly Rect CursorMode = new(607, 3, 67, 51);
        private static readonly Rect LeftHeader = new(160, 72, 335, 36);
        private static readonly Rect RightHeader = new(785, 72, 335, 36);

        public const int BoxRows = 5;
        public const int BoxColumns = 6;

        /// <summary>頭の文字の一覧の並び。灰色の文字も 1 つに数える。この前に「-----」「ピカチュウ」「英数字」がある。</summary>
        private const string Initials = "アイウエオカキクケコサシスセソタチツテトナニヌネノハヒフヘホマミムメモヤユヨラリルレロワヲン";

        /// <summary>本体のユーザー選びの、アイコンの中心の x（7 人の時）。</summary>
        private static readonly int[] UserCenters = { 179, 320, 461, 603, 744, 885, 1027 };

        private const int UserCenterY = 482;

        /// <summary>名前の頭の文字が、一覧の上から何番目か（0 から）。決められなければ -1。</summary>
        public static int InitialIndex(string name)
        {
            string first = name.Length == 0 ? string.Empty : name[..1].Normalize(NormalizationForm.FormD)[..1];
            first = Enlarge(first);
            int index = first.Length == 0 ? -1 : Initials.IndexOf(first, StringComparison.Ordinal);
            return index < 0 ? -1 : index + 3;
        }

        private static string Enlarge(string text) => new(text.Select(c =>
        {
            int at = "ァィゥェォッャュョヮ".IndexOf(c);
            return at < 0 ? c : "アイウエオツヤユヨワ"[at];
        }).ToArray());

        /// <summary>文字認識の読みちがいをそろえて比べるための形。濁点・半濁点と小さい文字、空白、記号のちがいを消す。</summary>
        public static string Key(string text)
        {
            var builder = new StringBuilder();
            foreach (char c in Enlarge(DiscordBot.ToKatakana(text.Normalize(NormalizationForm.FormKC)).Normalize(NormalizationForm.FormD)))
            {
                if (c is '一' or '―' or '-' or '‐' or '－' or 'ー')
                {
                    builder.Append('ー');
                }
                else if (char.IsLetterOrDigit(c))
                {
                    // カタカナと同じ形の漢字に読まれることがある。
                    int at = "二八力口工卜夕三".IndexOf(c);
                    builder.Append(at < 0 ? char.ToUpperInvariant(c) : "ニハカロエトタミ"[at]);
                }
            }

            return builder.ToString();
        }

        /// <summary>空白で分けた言葉と、最後に全部つなげた物（どれも Key の形）。</summary>
        public static string[] Words(string text) => text
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Append(text)
            .Select(Key)
            .Where(word => word.Length > 0)
            .Distinct()
            .ToArray();

        /// <summary>2 つの言葉のちがう文字の数（入れかえ・足す・消すを 1 と数える）。</summary>
        public static int Distance(string a, string b)
        {
            var row = Enumerable.Range(0, b.Length + 1).ToArray();
            for (int i = 1; i <= a.Length; i++)
            {
                int diagonal = row[0];
                row[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int next = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                    diagonal = row[j];
                    row[j] = next;
                }
            }

            return row[b.Length];
        }

        /// <summary>選ばれている行（オレンジの帯）の場所。無ければ null。</summary>
        public static Rect? FindBand(Mat baseBgr)
        {
            using var mask = new Mat();
            Cv2.InRange(baseBgr, new Scalar(0, 142, 204), new Scalar(50, 190, 250), mask);
            using Mat kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(25, 9));
            Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
            Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            List<Rect> bands = contours.Select(points => Cv2.BoundingRect(points))
                .Where(rect => rect.Width is >= 120 and <= 420 && rect.Height is >= 40 and <= 110)
                .OrderByDescending(rect => rect.Width * rect.Height)
                .ToList();
            return bands.Count == 0 ? null : bands[0];
        }

        /// <summary>ボックスのカーソルが、1 匹ずつ動かす赤い枠か。</summary>
        public static bool IsSingleMode(Mat baseBgr)
        {
            using var region = new Mat(baseBgr, CursorMode);
            Scalar mean = Cv2.Mean(region);
            return mean.Val2 > mean.Val1 + 15 && Math.Abs(mean.Val2 - 144) < 25;
        }

        /// <summary>持っている子が、ゲーム側（右）のボックスの上にあるか。カーソルのある側の名前の欄が暗くなる（差は、HOME 側で -19 以下、ゲーム側で +19 以上だった）。</summary>
        public static bool IsOnGameSide(Mat baseBgr) => Brightness(baseBgr, LeftHeader) - Brightness(baseBgr, RightHeader) > 0;

        private static double Brightness(Mat baseBgr, Rect area)
        {
            using var region = new Mat(baseBgr, area);
            Scalar mean = Cv2.Mean(region);
            return (mean.Val0 + mean.Val1 + mean.Val2) / 3;
        }

        /// <summary>ゲーム側のボックスのマスの、模様の強さ。空なら 2 くらい、ポケモンがいれば 20 以上。</summary>
        public static double GameCellDeviation(Mat baseBgr, int row, int column)
        {
            using var region = new Mat(baseBgr, new Rect(723 + column * 92 - 24, 165 + row * 75 - 24, 48, 48));
            using var gray = new Mat();
            Cv2.CvtColor(region, gray, ColorConversionCodes.BGR2GRAY);
            Cv2.MeanStdDev(gray, out _, out Scalar deviation);
            return deviation.Val0;
        }

        /// <summary>ゲーム側の一番左の列で、2 枚の画面の間に変わったマスのうち、一番下の段。無ければ -1。</summary>
        public static int LowestChangedRow(Mat before, Mat after)
        {
            for (int row = BoxRows - 1; row >= 0; row--)
            {
                var cell = new Rect(723 - 24, 165 + row * 75 - 24, 48, 48);
                using var first = new Mat(before, cell);
                using var second = new Mat(after, cell);
                using var gap = new Mat();
                Cv2.Absdiff(first, second, gap);
                Scalar mean = Cv2.Mean(gap);
                if ((mean.Val0 + mean.Val1 + mean.Val2) / 3 > 8)
                {
                    return row;
                }
            }

            return -1;
        }

        /// <summary>本体のユーザー選びで、選ばれているユーザー（0 から）。分からなければ -1。</summary>
        public static int SelectedUser(Mat baseBgr)
        {
            using var mask = new Mat(baseBgr.Size(), MatType.CV_8UC1, Scalar.All(0));
            var ranked = UserCenters.Select((x, index) =>
            {
                mask.SetTo(Scalar.All(0));
                Cv2.Circle(mask, new Point(x, UserCenterY), 66, Scalar.All(255), 3);
                Scalar mean = Cv2.Mean(baseBgr, mask);
                return (Index: index, Value: (mean.Val0 + mean.Val1 + mean.Val2) / 3);
            }).OrderByDescending(item => item.Value).ToList();
            return ranked[0].Value - ranked[1].Value > 40 ? ranked[0].Index : -1;
        }

        /// <summary>
        /// 一覧の index 番目（1 行 16 匹）の右上に付いている、ゲームへ連れて行けない印。無ければ null。
        /// 紫の盾はチャンピオンズに連れて行っている子、赤い丸はつないだゲームに来られない子。
        /// 6 行目から後ろは画面がずれるので見分けない（その時は、引き出せないと言われてから次の子を試す）。
        /// </summary>
        public static string? BlockedMark(Mat baseBgr, int index)
        {
            int row = index / 16;
            if (row >= 5)
            {
                return null;
            }

            var around = new Rect((int)(99 + 74.7 * (index % 16)) - 20, 144 + 74 * row - 20, 40, 40);
            using var region = new Mat(baseBgr, around);
            return Marks.Value.FirstOrDefault(mark =>
            {
                using var score = new Mat();
                Cv2.MatchTemplate(region, mark.Sample, score, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(score, out _, out double best);
                return best > 0.6;
            }).Name;
        }

        /// <summary>同じ印なら 0.73 以上、無い所は 0.4 より小さかった。</summary>
        private static readonly Lazy<(string? Name, Mat Sample)[]> Marks = new(() =>
            [("チャンピオンズに連れて行っている", LoadMark("champions")), ("このゲームに連れて来られない", LoadMark("unavailable"))]);

        private static Mat LoadMark(string name)
        {
            using Stream stream = typeof(HomeScreen).Assembly.GetManifestResourceStream($"HomeMark.{name}.png")!;
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return Cv2.ImDecode(memory.ToArray(), ImreadModes.Color);
        }

        /// <summary>本体のユーザー選びの、ユーザーのアイコン。</summary>
        public static Mat UserIcon(Mat baseBgr, int index) => Icon(baseBgr, UserCenters[index], UserCenterY, 60);

        /// <summary>HOME の、つなぐゲームを選ぶ画面の上に出ているユーザーのアイコン。</summary>
        public static Mat LinkedIcon(Mat baseBgr) => Icon(baseBgr, 775.5, 172, 26.5);

        /// <summary>HOME のユーザーの一覧で、選ばれている行（band）のアイコン。</summary>
        public static Mat ListIcon(Mat baseBgr, Rect band) => Icon(baseBgr, 886, band.Y + band.Height / 2.0, 20.5);

        /// <summary>丸く切られた本体のアイコンと、四角い HOME のアイコンを比べられるように、真ん中だけを同じ大きさにする。</summary>
        private static Mat Icon(Mat baseBgr, double x, double y, double halfSize)
        {
            double half = halfSize * 0.62;
            var area = Rect.FromLTRB((int)Math.Round(x - half), (int)Math.Round(y - half), (int)Math.Round(x + half) - 1, (int)Math.Round(y + half) - 1);
            using var region = new Mat(baseBgr, area);
            var icon = new Mat();
            Cv2.Resize(region, icon, new Size(24, 24), 0, 0, InterpolationFlags.Area);
            return icon;
        }

        /// <summary>同じ人なら差は 27 まで、違う人なら 49 以上だった。</summary>
        public static bool IsSameIcon(Mat a, Mat b) => IconDifference(a, b) < 38;

        private static double IconDifference(Mat a, Mat b)
        {
            using var gap = new Mat();
            Cv2.Absdiff(a, b, gap);
            Scalar mean = Cv2.Mean(gap);
            return (mean.Val0 + mean.Val1 + mean.Val2) / 3;
        }

        public static int UserCount => UserCenters.Length;

        public static Rect UserName(int index) => new(UserCenters[index] - 50, 556, 100, 44);
    }
}
