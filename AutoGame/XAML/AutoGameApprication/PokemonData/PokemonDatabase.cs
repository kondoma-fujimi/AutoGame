using System.Collections;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Resources;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AutoGameApprication.PokemonData
{
    /// <summary>ポケモン 1 種分の情報（PokemonData/pokemon_db.json の 1 件）。</summary>
    public sealed class PokemonEntry : INotifyPropertyChanged
    {
        private ImageSource? _sprite;

        /// <summary>全国図鑑No.</summary>
        public int DexNo { get; set; }

        /// <summary>日本語名。</summary>
        public string Name { get; set; } = string.Empty;

        public string NameEn { get; set; } = string.Empty;
        public string Identifier { get; set; } = string.Empty;
        public int Generation { get; set; }
        /// <summary>ふつうの姿のタイプ（「みず」など）。アローラのすがたなどの別の姿は、違うことがある。</summary>
        public List<string> Types { get; set; } = new();

        public List<string> EggGroups { get; set; } = new();

        /// <summary>メスの割合（8 分の何か）。-1 は性別不明。</summary>
        public int GenderRate { get; set; }

        public int HatchCounter { get; set; }
        public bool IsBaby { get; set; }
        public bool IsLegendary { get; set; }
        public bool IsMythical { get; set; }

        /// <summary>出現するゲームタイトル（GameTitles/*.json の id）。</summary>
        public List<string> Games { get; set; } = new();

        [JsonIgnore]
        public string DisplayText => $"{DexNo:0000} {Name}";

        [JsonIgnore]
        public string EggGroupText => EggGroups.Count == 0 ? string.Empty : string.Join("・", EggGroups);

        /// <summary>
        /// ドット絵。exe に埋め込んだ画像（Icon\ドットimage）を優先し、無ければダウンロード済みの画像を読む。
        /// どちらも無ければ null（ダウンロード後に通知する）。一度読んだ画像は覚えておく。
        /// </summary>
        [JsonIgnore]
        public ImageSource? Sprite
        {
            get
            {
                if (_sprite is null)
                {
                    _sprite = PokemonDatabase.LoadEmbeddedSprite(DexNo);
                }

                if (_sprite is null && File.Exists(PokemonDatabase.GetSpritePath(DexNo)))
                {
                    _sprite = PokemonDatabase.LoadImage(PokemonDatabase.GetSpritePath(DexNo));
                }

                return _sprite;
            }
        }

        /// <summary>画像を読み込まずに、ドット絵を持っているかだけを調べる。</summary>
        [JsonIgnore]
        public bool HasSprite => _sprite is not null || PokemonDatabase.HasSprite(DexNo);

        public event PropertyChangedEventHandler? PropertyChanged;

        internal void NotifySpriteChanged()
        {
            _sprite = null;
            OnPropertyChanged(nameof(Sprite));
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        public override string ToString() => DisplayText;
    }

    public sealed class PokemonGameInfo
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    public sealed class PokemonDatabaseFile
    {
        public string Source { get; set; } = string.Empty;
        public string GeneratedAt { get; set; } = string.Empty;
        public string SpriteUrlTemplate { get; set; } = string.Empty;
        public List<PokemonGameInfo> Games { get; set; } = new();
        public List<PokemonEntry> Pokemon { get; set; } = new();
    }

    /// <summary>
    /// ポケモンデータベース。図鑑No.・日本語名・出現ゲームタイトルは PokemonData/pokemon_db.json（tools/pokemon_db で生成）から読む。
    /// ドット絵は Icon\ドットimage に置いた画像を exe に埋め込んで使う。埋め込みに無いポケモンだけ、
    /// 初めて表示するときに %LOCALAPPDATA%\AutoGame\PokemonSprites へダウンロードする。
    /// </summary>
    public static class PokemonDatabase
    {
        public const string DirectoryName = "PokemonData";
        public const string FileName = "pokemon_db.json";
        private const string DefaultSpriteUrlTemplate =
            "https://raw.githubusercontent.com/PokeAPI/sprites/master/sprites/pokemon/{dexNo}.png";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
        private static readonly SemaphoreSlim DownloadLimiter = new(6);
        private static readonly HashSet<int> Downloading = new();
        private static PokemonDatabaseFile? _data;

        /// <summary>exe に埋め込んだドット絵が入っているフォルダ（WPF のリソース名は小文字になる）。</summary>
        private const string EmbeddedSpriteFolder = "icon/ドットimage/";
        private static readonly string[] EmbeddedSpriteExtensions = { ".png", ".gif", ".jpg", ".jpeg", ".bmp" };
        private static readonly object EmbeddedSpriteLock = new();
        private static Dictionary<int, string>? _embeddedSprites;
        private static ResourceManager? _resourceManager;
        private const int SpriteDecodeSize = 96;

        public static string FilePath => Path.Combine(AppContext.BaseDirectory, DirectoryName, FileName);

        public static string SpriteDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AutoGame",
            "PokemonSprites");

        /// <summary>読み込みに失敗したときの理由（成功時は null）。</summary>
        public static string? LoadError { get; private set; }

        public static PokemonDatabaseFile Data => _data ??= Load();

        public static IReadOnlyList<PokemonEntry> All => Data.Pokemon;

        /// <summary>ゲームタイトルに出現するポケモン。id が空かデータに無いタイトルなら全ポケモンを返す。</summary>
        public static IReadOnlyList<PokemonEntry> ForGame(string? gameTitleId)
        {
            if (string.IsNullOrWhiteSpace(gameTitleId) ||
                !Data.Games.Any(game => string.Equals(game.Id, gameTitleId, StringComparison.OrdinalIgnoreCase)))
            {
                return All;
            }

            return All
                .Where(entry => entry.Games.Any(game => string.Equals(game, gameTitleId, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        public static PokemonEntry? FindByDexNo(int dexNo) => All.FirstOrDefault(entry => entry.DexNo == dexNo);

        /// <summary>入力された文字（図鑑No.・日本語名・英語名）からポケモンを探す。</summary>
        public static PokemonEntry? Find(string? text, IEnumerable<PokemonEntry> candidates)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            text = text.Trim();
            List<PokemonEntry> list = candidates.ToList();
            string numberPart = text.Split(' ', '　')[0].TrimStart('#', 'N', 'o', '.');
            if (int.TryParse(numberPart, out int dexNo))
            {
                return list.FirstOrDefault(entry => entry.DexNo == dexNo);
            }

            return list.FirstOrDefault(entry => string.Equals(entry.Name, text, StringComparison.Ordinal))
                ?? list.FirstOrDefault(entry => string.Equals(entry.DisplayText, text, StringComparison.Ordinal))
                ?? list.FirstOrDefault(entry => string.Equals(entry.NameEn, text, StringComparison.OrdinalIgnoreCase))
                ?? list.FirstOrDefault(entry => entry.Name.StartsWith(text, StringComparison.Ordinal));
        }

        public static bool Matches(PokemonEntry entry, string? filter)
        {
            if (string.IsNullOrWhiteSpace(filter))
            {
                return true;
            }

            filter = filter.Trim();
            return entry.Name.Contains(filter, StringComparison.Ordinal) ||
                entry.NameEn.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                entry.DexNo.ToString().Equals(filter.TrimStart('0'), StringComparison.Ordinal) ||
                entry.DexNo.ToString("0000").StartsWith(filter, StringComparison.Ordinal);
        }

        public static string GetSpritePath(int dexNo) => Path.Combine(SpriteDirectory, $"{dexNo}.png");

        /// <summary>埋め込み画像かダウンロード済みの画像があるか（画像そのものは読み込まない）。</summary>
        public static bool HasSprite(int dexNo) => HasEmbeddedSprite(dexNo) || File.Exists(GetSpritePath(dexNo));

        public static bool HasEmbeddedSprite(int dexNo) => EmbeddedSprites.ContainsKey(dexNo);

        /// <summary>exe に埋め込んだドット絵を読み込む。埋め込みに無ければ null。</summary>
        internal static ImageSource? LoadEmbeddedSprite(int dexNo)
        {
            if (!EmbeddedSprites.TryGetValue(dexNo, out string? key) || _resourceManager is null)
            {
                return null;
            }

            try
            {
                using Stream? stream = _resourceManager.GetStream(key);
                return stream is null ? null : LoadImage(stream);
            }
            catch (Exception exception) when (exception is IOException or MissingManifestResourceException or InvalidOperationException)
            {
                AppLog.Write($"埋め込みのドット絵を読み込めませんでした（No.{dexNo} {key}）: {exception.Message}");
                return null;
            }
        }

        /// <summary>図鑑No. → 埋め込みリソース名。初めて使うときに 1 回だけ一覧を作る（画像はまだ読まない）。</summary>
        private static Dictionary<int, string> EmbeddedSprites
        {
            get
            {
                if (_embeddedSprites is not null)
                {
                    return _embeddedSprites;
                }

                lock (EmbeddedSpriteLock)
                {
                    return _embeddedSprites ??= FindEmbeddedSprites();
                }
            }
        }

        private static Dictionary<int, string> FindEmbeddedSprites()
        {
            var result = new Dictionary<int, string>();
            var scores = new Dictionary<int, int>();
            try
            {
                Assembly assembly = typeof(PokemonDatabase).Assembly;
                string resourceName = assembly.GetName().Name + ".g";
                using Stream? stream = assembly.GetManifestResourceStream(resourceName + ".resources");
                if (stream is null)
                {
                    return result;
                }

                _resourceManager = new ResourceManager(resourceName, assembly);
                Dictionary<string, int> dexNoByName = BuildNameLookup();
                using var reader = new ResourceReader(stream);
                IDictionaryEnumerator enumerator = reader.GetEnumerator();
                while (enumerator.MoveNext())
                {
                    if (enumerator.Key is not string key ||
                        !Uri.UnescapeDataString(key).StartsWith(EmbeddedSpriteFolder, StringComparison.OrdinalIgnoreCase) ||
                        !EmbeddedSpriteExtensions.Contains(Path.GetExtension(key), StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string fileName = Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(key));
                    if (TryParseSpriteFileName(fileName, dexNoByName, out int dexNo, out int score) &&
                        (!scores.TryGetValue(dexNo, out int bestScore) || score < bestScore))
                    {
                        result[dexNo] = key;
                        scores[dexNo] = score;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or BadImageFormatException or InvalidOperationException or ArgumentException)
            {
                AppLog.Write($"埋め込みのドット絵の一覧を作れませんでした: {exception.Message}");
            }

            return result;
        }

        private static Dictionary<string, int> BuildNameLookup()
        {
            var lookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (PokemonEntry entry in All)
            {
                foreach (string name in new[] { entry.Name, entry.NameEn, entry.Identifier })
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        lookup.TryAdd(name.Trim(), entry.DexNo);
                    }
                }
            }

            return lookup;
        }

        /// <summary>
        /// ファイル名から図鑑No.を読み取る。score が小さいほど確かな一致（同じ図鑑No.なら小さい方を使う）。
        /// 0: 数字だけ（25 / 0025） 1: 名前（ピカチュウ / pikachu）
        /// 2: 英字＋数字（n25 / pm0025） 3: 後ろに続きがあるもの（n25a などのフォルム違い、0025_pikachu）。
        /// </summary>
        private static bool TryParseSpriteFileName(string fileName, Dictionary<string, int> dexNoByName, out int dexNo, out int score)
        {
            fileName = fileName.Trim();
            score = 0;
            if (fileName.Length > 0 && fileName.All(char.IsAsciiDigit) && int.TryParse(fileName, out dexNo) && dexNo > 0)
            {
                return true;
            }

            score = 1;
            if (dexNoByName.TryGetValue(fileName, out dexNo))
            {
                return true;
            }

            int start = fileName.ToList().FindIndex(char.IsAsciiDigit);
            if (start >= 0)
            {
                string digits = new(fileName.Skip(start).TakeWhile(char.IsAsciiDigit).ToArray());
                if (int.TryParse(digits, out dexNo) && dexNo > 0)
                {
                    score = start + digits.Length == fileName.Length ? 2 : 3;
                    return true;
                }
            }

            dexNo = 0;
            return false;
        }

        /// <summary>まだ持っていないドット絵をダウンロードする。取得できたものは Sprite の変更を通知する。</summary>
        public static async Task DownloadMissingSpritesAsync(IEnumerable<PokemonEntry> entries, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(SpriteDirectory);
            var tasks = new List<Task>();
            foreach (PokemonEntry entry in entries)
            {
                if (HasSprite(entry.DexNo))
                {
                    continue;
                }

                lock (Downloading)
                {
                    if (!Downloading.Add(entry.DexNo))
                    {
                        continue;
                    }
                }

                tasks.Add(DownloadSpriteAsync(entry, cancellationToken));
            }

            await Task.WhenAll(tasks);
        }

        private static async Task DownloadSpriteAsync(PokemonEntry entry, CancellationToken cancellationToken)
        {
            try
            {
                await DownloadLimiter.WaitAsync(cancellationToken);
                try
                {
                    string template = string.IsNullOrWhiteSpace(Data.SpriteUrlTemplate) ? DefaultSpriteUrlTemplate : Data.SpriteUrlTemplate;
                    string url = template.Replace("{dexNo}", entry.DexNo.ToString());
                    byte[] bytes = await Http.GetByteArrayAsync(url, cancellationToken);
                    string path = GetSpritePath(entry.DexNo);
                    string temporaryPath = path + ".tmp";
                    await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken);
                    File.Move(temporaryPath, path, overwrite: true);
                }
                finally
                {
                    DownloadLimiter.Release();
                }

                System.Windows.Application.Current?.Dispatcher.BeginInvoke(entry.NotifySpriteChanged);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"ドット絵を取得できませんでした（No.{entry.DexNo} {entry.Name}）: {exception.Message}");
            }
            finally
            {
                lock (Downloading)
                {
                    Downloading.Remove(entry.DexNo);
                }
            }
        }

        internal static ImageSource? LoadImage(string path)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(path);
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception exception) when (exception is IOException or NotSupportedException or UriFormatException)
            {
                return null;
            }
        }

        private static ImageSource? LoadImage(Stream stream)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                // 一覧の表示サイズ（96）で展開する。大きな画像に差し替えてもメモリを使いすぎないようにする。
                image.DecodePixelWidth = SpriteDecodeSize;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception exception) when (exception is IOException or NotSupportedException or FileFormatException)
            {
                return null;
            }
        }

        private static PokemonDatabaseFile Load()
        {
            try
            {
                PokemonDatabaseFile? data = JsonSerializer.Deserialize<PokemonDatabaseFile>(File.ReadAllText(FilePath), JsonOptions);
                if (data is null)
                {
                    throw new InvalidDataException("中身が空です。");
                }

                data.Pokemon = data.Pokemon.OrderBy(entry => entry.DexNo).ToList();
                LoadError = null;
                AppLog.Write($"ポケモンデータベースを読み込みました: {data.Pokemon.Count}種（{data.GeneratedAt}）");
                return data;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                LoadError = $"ポケモンデータベース（{FilePath}）を読み込めませんでした: {exception.Message}";
                AppLog.Write(LoadError);
                return new PokemonDatabaseFile();
            }
        }
    }
}
