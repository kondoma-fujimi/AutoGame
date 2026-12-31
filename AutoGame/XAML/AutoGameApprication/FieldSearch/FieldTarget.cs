using System.IO;
using System.Text.Json;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>色の範囲と、その色が要る割合（OpenCV の HSV。色相 0〜179、彩度・明るさ 0〜255）。</summary>
    public sealed class FieldColor
    {
        /// <summary>HueMax より大きければ、179 と 0 をまたぐ範囲（赤）。</summary>
        public int HueMin { get; set; }
        public int HueMax { get; set; }
        public int SaturationMin { get; set; }
        public int ValueMin { get; set; }
        public int ValueMax { get; set; } = 255;

        /// <summary>この色の部分がこの割合以上なら当てはまるとみなす。</summary>
        public double MinRatio { get; set; } = 0.05;
    }

    /// <summary>
    /// フィールドで探すポケモン 1 種類分の設定。モデル用フォルダーの「名前.json」と、その中に書いた ONNX ファイルの組。
    /// ポケモンを増やす時は、この組をフォルダーに足す（コードは変えない）。
    /// </summary>
    public sealed class FieldTarget
    {
        public string Name { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public int InputWidth { get; set; } = 1024;
        public int InputHeight { get; set; } = 576;

        /// <summary>この点数以上を「いる」とみなす。</summary>
        public double Threshold { get; set; } = 0.5;

        /// <summary>色違いの体の色。枠の中を見る。</summary>
        public FieldColor Shiny { get; set; } = new();

        /// <summary>まわりにあるはずの色（水の中のポケモンなら水の色）。枠の外側を見る。null なら見ない。</summary>
        public FieldColor? Around { get; set; }

        /// <summary>
        /// 似た色を持つ別のポケモンの色（ヘイラッシャの色違いなら、縁が黄色いカジリガメの茶色い甲羅）。
        /// 枠の中で、この色が色違いの色の MinRatio 倍以上あれば、色違いとみなさない。null なら見ない。
        /// </summary>
        public FieldColor? Unlike { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public string ModelPath { get; private set; } = string.Empty;

        public override string ToString() => Name;

        /// <summary>モデルの置き場所。ファイルが 100MB を超えるので、リポジトリには入れない。</summary>
        public static string DefaultFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AutoGame", "FieldModels");

        public static FieldTarget Load(string jsonPath)
        {
            FieldTarget target = JsonSerializer.Deserialize<FieldTarget>(File.ReadAllText(jsonPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException("中身が空です。");
            // 設定ファイルの隣にあるファイルだけを使う。
            target.ModelPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(jsonPath))!, Path.GetFileName(target.Model));
            if (target.Name.Length == 0 || target.InputWidth <= 0 || target.InputHeight <= 0)
            {
                throw new InvalidDataException("name か inputWidth / inputHeight がありません。");
            }

            if (!File.Exists(target.ModelPath))
            {
                throw new FileNotFoundException($"モデル「{Path.GetFileName(target.ModelPath)}」がありません。");
            }

            return target;
        }

        public static List<FieldTarget> LoadAll(string folder, Action<string> log)
        {
            var targets = new List<FieldTarget>();
            if (!Directory.Exists(folder))
            {
                return targets;
            }

            foreach (string path in Directory.GetFiles(folder, "*.json").OrderBy(path => path, StringComparer.Ordinal))
            {
                try
                {
                    targets.Add(Load(path));
                }
                catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
                {
                    log($"「{Path.GetFileName(path)}」を読めませんでした: {exception.Message}");
                }
            }

            return targets;
        }
    }
}
