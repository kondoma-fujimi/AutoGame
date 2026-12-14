using System.ComponentModel;
using System.IO;
using System.Net.Http;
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

        /// <summary>ドット絵。ダウンロード済みなら読み込み、未取得なら null（取得後に通知する）。</summary>
        [JsonIgnore]
        public ImageSource? Sprite
        {
            get
            {
                if (_sprite is null && File.Exists(PokemonDatabase.GetSpritePath(DexNo)))
                {
                    _sprite = PokemonDatabase.LoadImage(PokemonDatabase.GetSpritePath(DexNo));
                }

                return _sprite;
            }
        }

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
    /// ドット絵はリポジトリに含めず、初めて表示するときに %LOCALAPPDATA%\AutoGame\PokemonSprites へダウンロードする。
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

        /// <summary>まだ持っていないドット絵をダウンロードする。取得できたものは Sprite の変更を通知する。</summary>
        public static async Task DownloadMissingSpritesAsync(IEnumerable<PokemonEntry> entries, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(SpriteDirectory);
            var tasks = new List<Task>();
            foreach (PokemonEntry entry in entries)
            {
                if (File.Exists(GetSpritePath(entry.DexNo)))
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
