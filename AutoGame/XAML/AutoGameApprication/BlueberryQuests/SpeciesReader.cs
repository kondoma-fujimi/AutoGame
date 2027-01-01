using AutoGameApprication.Automation.Vision;
using AutoGameApprication.EggHatching;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace AutoGameApprication.BlueberryQuests
{
    /// <summary>戦闘の画面（1280x720）に出ている相手の名前を読み、図鑑のどのポケモンかを決める。</summary>
    public sealed class SpeciesReader
    {
        private readonly IMapLabelReader _ocr;
        private readonly List<(string Name, string Exact, string Loose)> _names;

        public SpeciesReader(IMapLabelReader ocr, IEnumerable<string> names)
        {
            _ocr = ocr;
            _names = names.Select(name => (name, PokemonNameMatcher.Normalize(name), PokemonNameMatcher.Loose(name))).ToList();
        }

        /// <summary>1 匹に決まらない時は null。まちがった名前で学習しないよう、あいまいな時は決めない。</summary>
        public string? Read(Mat frame)
        {
            if (BattleScreen.FindEnemyName(frame) is not { } area)
            {
                return null;
            }

            using var name = new Mat(frame, area);
            if (ReadName(name) is { } found)
            {
                return found;
            }

            // 白い字が明るい壁や枯れ草に重なると読めない。細くて白い所だけを残して、黒い字に直して読み直す。
            foreach (int size in new[] { 9, 15 })
            {
                using Mat cleaned = KeepWhiteLetters(name, size);
                if (ReadName(cleaned) is { } again)
                {
                    return again;
                }
            }

            return null;
        }

        private string? ReadName(Mat name)
        {
            // 短い名前は文字認識が見落とすことがあるので、横に 2 つ並べた画像でも読む。
            using var twice = new Mat();
            Cv2.HConcat(new[] { name, name }, twice);
            List<string> texts = _ocr.Read(name, new Rect(0, 0, name.Width, name.Height)).Concat(_ocr.Read(twice, new Rect(0, 0, twice.Width, twice.Height)))
                .Select(label => label.Text).ToList();
            return Resolve(texts);
        }

        private static Mat KeepWhiteLetters(Mat name, int size)
        {
            Mat[] channels = Cv2.Split(name);
            try
            {
                // 3 色のうちいちばん暗い値は、白い字だけが高くなる。
                using var white = new Mat();
                Cv2.Min(channels[0], channels[1], white);
                Cv2.Min(white, channels[2], white);
                using Mat kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(size, size));
                using var letters = new Mat();
                Cv2.MorphologyEx(white, letters, MorphTypes.TopHat, kernel);
                Cv2.Normalize(letters, letters, 0, 255, NormTypes.MinMax);
                using var dark = new Mat();
                Cv2.BitwiseNot(letters, dark);
                var result = new Mat();
                Cv2.CvtColor(dark, result, ColorConversionCodes.GRAY2BGR);
                return result;
            }
            finally
            {
                foreach (Mat channel in channels)
                {
                    channel.Dispose();
                }
            }
        }

        /// <summary>そのまま同じ名前を優先し、無ければ、読み違いをそろえて 1 匹だけに決まる時に返す。</summary>
        public string? Resolve(IReadOnlyList<string> texts)
        {
            List<string> keys = texts.Select(PokemonNameMatcher.Normalize).Where(text => text.Length > 1).ToList();
            List<string> exact = _names.Where(item => keys.Any(key => key == item.Exact || key == item.Exact + item.Exact)).Select(item => item.Name).ToList();
            if (exact.Count > 0)
            {
                return exact.Count == 1 ? exact[0] : null;
            }

            List<string> loose = texts.Select(PokemonNameMatcher.Loose).Where(text => text.Length > 1).ToList();
            var near = _names
                .Select(item => (item.Name, Distance: loose.Min(text => (int?)Math.Min(
                    PokemonNameMatcher.Distance(text, item.Loose), PokemonNameMatcher.Distance(text, item.Loose + item.Loose))) ?? int.MaxValue, item.Loose.Length))
                .Where(item => item.Distance <= (item.Length >= 4 ? 1 : 0))
                .OrderBy(item => item.Distance)
                .ToList();
            return near.Count == 1 || near.Count > 1 && near[0].Distance < near[1].Distance ? near[0].Name : null;
        }
    }
}
