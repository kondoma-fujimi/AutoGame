using System.IO;
using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    /// <summary>
    /// ボックス画面の右上、名前の左に出るボールのアイコンを見分ける。
    /// 見本は実機の画面から切り出した画像（Balls フォルダー）。見本のあるボールだけを選べる。
    /// </summary>
    public static class BallIcons
    {
        /// <summary>アイコンの場所（1280x720 基準）。見本の画像もこの範囲を切り出したもの。</summary>
        public static readonly OpenCvSharp.Rect Area = new(856, 8, 40, 38);

        /// <summary>1 画素の色の差の平均（0～255）が、これより大きければ、どのボールとも言わない。</summary>
        private const double MaxDifference = 15;

        /// <summary>2 番目に近い見本との差が、これより小さければ、どちらとも言わない。</summary>
        private const double MinMargin = 4;

        private static readonly (string Name, string File)[] All =
        {
            ("モンスターボール", "poke"), ("スーパーボール", "great"), ("ハイパーボール", "ultra"), ("マスターボール", "master"),
            ("プレミアボール", "premier"), ("ネットボール", "net"), ("ネストボール", "nest"), ("ダイブボール", "dive"),
            ("ダークボール", "dusk"), ("タイマーボール", "timer"), ("クイックボール", "quick"), ("リピートボール", "repeat"),
            ("ゴージャスボール", "luxury"), ("ヒールボール", "heal"), ("フレンドボール", "friend"), ("ラブラブボール", "love"),
            ("ルアーボール", "lure"), ("レベルボール", "level"), ("ヘビーボール", "heavy"), ("スピードボール", "fast"),
            ("ムーンボール", "moon"), ("ドリームボール", "dream"), ("サファリボール", "safari"), ("コンペボール", "sport"),
            ("ウルトラボール", "beast"), ("プレシャスボール", "cherish")
        };

        private static readonly Lazy<IReadOnlyList<(string Name, Mat Icon)>> Samples = new(LoadSamples);

        /// <summary>見本があって、見分けられるボールの名前。</summary>
        public static IReadOnlyList<string> Names => Samples.Value.Select(sample => sample.Name).ToList();

        /// <summary>入力された名前（ひらがな、「ボール」の省略も可）を、見分けられるボールの名前にする。無ければ null。</summary>
        public static string? Find(string text)
        {
            string name = DiscordBot.ToKatakana(text.Trim());
            return Names.FirstOrDefault(ball => ball == name || ball == name + "ボール");
        }

        /// <summary>1280x720 のボックス画面から、カーソルのポケモンのボールを読む。見分けられなければ null。</summary>
        public static string? Read(Mat baseBgr, out double difference)
        {
            difference = double.MaxValue;
            using var icon = new Mat(baseBgr, Area);
            var ranked = Samples.Value.Select(sample => (sample.Name, Difference: Difference(icon, sample.Icon)))
                .OrderBy(item => item.Difference)
                .ToList();
            if (ranked.Count == 0)
            {
                return null;
            }

            difference = ranked[0].Difference;
            bool clear = ranked.Count == 1 || ranked[1].Difference - difference >= MinMargin;
            return difference <= MaxDifference && clear ? ranked[0].Name : null;
        }

        /// <summary>丸いアイコンの内側の色の差の平均。映像のにじみで 1 画素ずれることがあるので、ずらして一番近い値を使う。</summary>
        private static double Difference(Mat icon, Mat sample)
        {
            const int inset = 6;
            var size = new OpenCvSharp.Size(Area.Width - inset * 2, Area.Height - inset * 2);
            using var center = new Mat(sample, new OpenCvSharp.Rect(inset, inset, size.Width, size.Height));
            double best = double.MaxValue;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    using var shifted = new Mat(icon, new OpenCvSharp.Rect(inset + dx, inset + dy, size.Width, size.Height));
                    using var gap = new Mat();
                    Cv2.Absdiff(shifted, center, gap);
                    Scalar mean = Cv2.Mean(gap);
                    best = Math.Min(best, (mean.Val0 + mean.Val1 + mean.Val2) / 3);
                }
            }

            return best;
        }

        private static IReadOnlyList<(string, Mat)> LoadSamples()
        {
            var samples = new List<(string, Mat)>();
            foreach ((string name, string file) in All)
            {
                using Stream? stream = typeof(BallIcons).Assembly.GetManifestResourceStream($"Ball.{file}.png");
                if (stream is null)
                {
                    continue;
                }

                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                Mat icon = Cv2.ImDecode(memory.ToArray(), ImreadModes.Color);
                if (icon.Size() == Area.Size)
                {
                    samples.Add((name, icon));
                }
            }

            return samples;
        }
    }
}
