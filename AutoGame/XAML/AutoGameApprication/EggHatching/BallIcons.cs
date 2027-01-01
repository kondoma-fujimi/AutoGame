using System.IO;
using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    /// <summary>
    /// 名前の左に出るボールのアイコンを見分ける。ゲームのボックス画面とポケモン HOME では絵柄が違うので、見本も分ける。
    /// ゲーム側の見本が無いボールは、HOME から持ってきた子（HOME でボールが分かっている）を見た時に覚える。
    /// </summary>
    public static class BallIcons
    {
        /// <summary>ゲームのボックス画面のアイコンの場所（1280x720 基準）。見本の画像もこの範囲。</summary>
        public static readonly Rect GameArea = new(856, 8, 40, 38);

        /// <summary>HOME の画面の下の情報のアイコンの場所（1280x720 基準）。見本は 1920x1080 から切り出した 56x56。</summary>
        public static readonly Rect HomeArea = new(27, 569, 37, 37);

        /// <summary>1 画素の色の差の平均（0～255）が、これより大きければ、どのボールとも言わない。</summary>
        private const double MaxDifference = 15;

        /// <summary>2 番目に近い見本との差が、これより小さければ、どちらとも言わない。</summary>
        private const double MinMargin = 4;

        /// <summary>HOME ではぼかして比べるので、見本どうしの差も縮む（一番近い組で 9 くらい）。</summary>
        private const double MinHomeMargin = 2.5;

        private const int Inset = 6;

        private static readonly Size BlurSize = new(5, 5);

        // マスターボールとプレシャスボールは、タマゴに受けつがれない（モンスターボールになる）ので、選べるようにはしない。
        private static readonly (string Name, string File)[] All =
        {
            ("モンスターボール", "poke"), ("スーパーボール", "great"), ("ハイパーボール", "ultra"),
            ("プレミアボール", "premier"), ("ネットボール", "net"), ("ネストボール", "nest"), ("ダイブボール", "dive"),
            ("ダークボール", "dusk"), ("タイマーボール", "timer"), ("クイックボール", "quick"), ("リピートボール", "repeat"),
            ("ゴージャスボール", "luxury"), ("ヒールボール", "heal"), ("フレンドボール", "friend"), ("ラブラブボール", "love"),
            ("ルアーボール", "lure"), ("レベルボール", "level"), ("ヘビーボール", "heavy"), ("スピードボール", "fast"),
            ("ムーンボール", "moon"), ("ドリームボール", "dream"), ("サファリボール", "safari"), ("コンペボール", "sport"),
            ("ウルトラボール", "beast")
        };

        /// <summary>選べないが、HOME で見まちがえないように比べる物。</summary>
        private static readonly string[] HomeOthers =
        {
            "master", "cherish", "hisui_dark_a", "hisui_dark_b", "hisui_feather", "hisui_great", "hisui_poke", "hisui_ultra"
        };

        private static readonly Lazy<List<(string Name, Mat Icon)>> GameSamples = new(LoadGameSamples);
        private static readonly Lazy<List<(string Name, Mat Icon)>> HomeSamples = new(LoadHomeSamples);

        /// <summary>選べるボールの名前（ゲームか HOME のどちらかで見分けられるもの）。</summary>
        public static IReadOnlyList<string> Names => All.Select(ball => ball.Name)
            .Where(name => CanReadInGame(name) || HomeSamples.Value.Any(sample => sample.Name == name))
            .ToList();

        /// <summary>ゲームのボックス画面で見分けられるか。</summary>
        public static bool CanReadInGame(string name)
        {
            lock (GameSamples)
            {
                return GameSamples.Value.Any(sample => sample.Name == name);
            }
        }

        /// <summary>入力された名前（ひらがな、「ボール」の省略も可）を、選べるボールの名前にする。無ければ null。</summary>
        public static string? Find(string text)
        {
            string name = DiscordBot.ToKatakana(text.Trim());
            return Names.FirstOrDefault(ball => ball == name || ball == name + "ボール");
        }

        /// <summary>ゲームのボックス画面（1280x720）から、カーソルのポケモンのボールを読む。見分けられなければ null。</summary>
        public static string? Read(Mat baseBgr, out double difference)
        {
            lock (GameSamples)
            {
                return Nearest(baseBgr, GameArea, GameSamples.Value, out difference);
            }
        }

        /// <summary>HOME の画面（1280x720）から、カーソルのポケモンのボールを読む。見分けられなければ null。選べないボールの時は、その見本の名前を返す。</summary>
        public static string? ReadInHome(Mat baseBgr, out double difference)
        {
            // 見本は 1920x1080 から切り出したもので、画面とは細かいにじみ方が違う。両方を少しぼかしてから比べる。
            using var blurred = new Mat();
            Cv2.GaussianBlur(baseBgr, blurred, BlurSize, 0);
            return Nearest(blurred, HomeArea, HomeSamples.Value, out difference, MinHomeMargin);
        }

        /// <summary>HOME でボールが分かっている子の、ゲームの画面のアイコンを見本として覚える。</summary>
        public static void LearnInGame(Mat baseBgr, string name)
        {
            string? file = All.Where(ball => ball.Name == name).Select(ball => ball.File).FirstOrDefault();
            if (file is null || CanReadInGame(name))
            {
                return;
            }

            using var region = new Mat(baseBgr, GameArea);
            lock (GameSamples)
            {
                GameSamples.Value.Add((name, region.Clone()));
            }

            Cv2.ImEncode(".png", region, out byte[] png);
            Directory.CreateDirectory(LearnedFolder);
            File.WriteAllBytes(Path.Combine(LearnedFolder, file + ".png"), png);
        }

        private static string LearnedFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoGame", "Balls");

        private static string? Nearest(Mat baseBgr, Rect area, List<(string Name, Mat Icon)> samples, out double difference, double margin = MinMargin)
        {
            difference = double.MaxValue;
            using var icon = new Mat(baseBgr, area);
            var ranked = samples.Select(sample => (sample.Name, Difference: Difference(icon, sample.Icon)))
                .OrderBy(item => item.Difference)
                .ToList();
            if (ranked.Count == 0)
            {
                return null;
            }

            difference = ranked[0].Difference;
            bool clear = ranked.Count == 1 || ranked[1].Difference - difference >= margin;
            return difference <= MaxDifference && clear ? ranked[0].Name : null;
        }

        /// <summary>アイコンの内側の色の差の平均。映像のにじみで 1 画素ずれることがあるので、ずらして一番近い値を使う。</summary>
        private static double Difference(Mat icon, Mat sample)
        {
            var size = new Size(icon.Width - Inset * 2, icon.Height - Inset * 2);
            using var center = new Mat(sample, new Rect(Inset, Inset, size.Width, size.Height));
            double best = double.MaxValue;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    using var shifted = new Mat(icon, new Rect(Inset + dx, Inset + dy, size.Width, size.Height));
                    using var gap = new Mat();
                    Cv2.Absdiff(shifted, center, gap);
                    Scalar mean = Cv2.Mean(gap);
                    best = Math.Min(best, (mean.Val0 + mean.Val1 + mean.Val2) / 3);
                }
            }

            return best;
        }

        private static List<(string, Mat)> LoadGameSamples()
        {
            var samples = new List<(string, Mat)>();
            foreach ((string name, string file) in All)
            {
                string learned = Path.Combine(LearnedFolder, file + ".png");
                byte[]? png = ReadResource($"Ball.{file}.png") ?? (File.Exists(learned) ? File.ReadAllBytes(learned) : null);
                if (png is not null && Cv2.ImDecode(png, ImreadModes.Color) is { } icon && icon.Size() == GameArea.Size)
                {
                    samples.Add((name, icon));
                }
            }

            return samples;
        }

        private static List<(string, Mat)> LoadHomeSamples()
        {
            var samples = new List<(string, Mat)>();
            foreach ((string name, string file) in All.Concat(HomeOthers.Select(file => (file, file))))
            {
                if (ReadResource($"HomeBall.{file}.png") is { } png)
                {
                    using Mat large = Cv2.ImDecode(png, ImreadModes.Color);
                    var icon = new Mat();
                    Cv2.Resize(large, icon, HomeArea.Size, 0, 0, InterpolationFlags.Area);
                    Cv2.GaussianBlur(icon, icon, BlurSize, 0);
                    samples.Add((name, icon));
                }
            }

            return samples;
        }

        private static byte[]? ReadResource(string name)
        {
            using Stream? stream = typeof(BallIcons).Assembly.GetManifestResourceStream(name);
            if (stream is null)
            {
                return null;
            }

            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }
    }
}
