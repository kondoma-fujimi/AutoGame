using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoGameApprication.Controller
{
    /// <summary>
    /// 1 つのボタンにゲーム内で割り当てられている操作。
    /// </summary>
    public sealed class ControllerButtonAssignment
    {
        /// <summary>Switch のボタン。</summary>
        public SwitchButton Button { get; set; }

        /// <summary>プログラムから操作を探すための名前（例: "OpenMenu"）。</summary>
        public string Action { get; set; } = string.Empty;

        /// <summary>設計資料に書かれている説明（例: "メニュー画面を開く"）。</summary>
        public string Description { get; set; } = string.Empty;
    }

    /// <summary>
    /// 映像に映っている画面がどのタイトルかを判定するための画像。
    /// 画像ファイルは GameTitles フォルダーからの相対パスで書く。
    /// </summary>
    public sealed class TitleDetectionSettings
    {
        /// <summary>タイトル画面のロゴ。位置が決まっているので、その周りだけを探す。</summary>
        public List<TitleScreenTemplate> TitleScreens { get; set; } = new();

        /// <summary>HOME メニューのソフトアイコン。左端（起動中のソフト）の範囲を、大きさを変えながら探す。</summary>
        public List<string> HomeIcons { get; set; } = new();
    }

    /// <summary>タイトル画面のロゴ画像と、1280x720 に縮めた画面での左上の位置。</summary>
    public sealed class TitleScreenTemplate
    {
        public string File { get; set; } = string.Empty;
        public int X { get; set; }
        public int Y { get; set; }

        /// <summary>位置のずれを吸収するため、この画素数まで周りを探す（1280x720 基準）。</summary>
        public int Margin { get; set; } = 48;
    }

    /// <summary>
    /// ゲームタイトル毎のコントローラー設定。GameTitles/*.json を 1 ファイル 1 タイトルで読み込む。
    /// </summary>
    public sealed class GameControllerProfile
    {
        /// <summary>タイトルの識別子。プロジェクトファイルの GameTitleId に保存される。</summary>
        public string Id { get; set; } = string.Empty;

        /// <summary>画面に表示するタイトル名。</summary>
        public string DisplayName { get; set; } = string.Empty;

        /// <summary>タイトル選択に並べる順番（小さいほど上）。</summary>
        public int Order { get; set; } = 100;

        public List<ControllerButtonAssignment> Buttons { get; set; } = new();

        /// <summary>映像からこのタイトルを見分けるための画像。省略可。</summary>
        public TitleDetectionSettings? Detection { get; set; }

        /// <summary>操作名に割り当てられたボタンを返す（複数ある場合は先頭）。</summary>
        public SwitchButton? FindButton(string action)
        {
            return Buttons
                .FirstOrDefault(assignment => string.Equals(assignment.Action, action, StringComparison.OrdinalIgnoreCase))
                ?.Button;
        }

        /// <summary>操作名に割り当てられたボタンを返す。見つからなければ例外。</summary>
        public SwitchButton GetButton(string action)
        {
            return FindButton(action)
                ?? throw new KeyNotFoundException($"{DisplayName} のコントローラー設定に操作「{action}」がありません。");
        }

        /// <summary>ボタンに割り当てられた操作の一覧。</summary>
        public IEnumerable<ControllerButtonAssignment> GetAssignments(SwitchButton button)
        {
            return Buttons.Where(assignment => assignment.Button == button);
        }

        public override string ToString() => DisplayName;
    }

    /// <summary>
    /// 実行ファイルと同じ場所の GameTitles フォルダーから、ゲームタイトル毎のコントローラー設定を読み込む。
    /// </summary>
    public static class GameTitleCatalog
    {
        public const string DirectoryName = "GameTitles";

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private static IReadOnlyList<GameControllerProfile>? _profiles;

        public static string DirectoryPath => Path.Combine(AppContext.BaseDirectory, DirectoryName);

        /// <summary>読み込み済みのタイトル一覧（order、表示名の順）。</summary>
        public static IReadOnlyList<GameControllerProfile> Profiles => _profiles ??= LoadAll(DirectoryPath);

        /// <summary>ソード・シールドの識別子（GameTitles/pokemon_swsh.json の id）。</summary>
        public const string SwordShieldId = "pokemon_swsh";

        /// <summary>プロジェクトのゲームがソード・シールドか。識別子の無い古い設定ファイルは、タイトル名で見る。</summary>
        public static bool IsSwordShield(string? gameTitleId, string? gameTitle) =>
            string.Equals(Find(gameTitleId, gameTitle)?.Id, SwordShieldId, StringComparison.OrdinalIgnoreCase);

        public static IReadOnlyList<GameControllerProfile> LoadAll(string directory)
        {
            var profiles = new List<GameControllerProfile>();
            if (!Directory.Exists(directory))
            {
                AppLog.Write($"ゲームタイトル設定フォルダーが見つかりません: {directory}");
                return profiles;
            }

            foreach (string path in Directory.EnumerateFiles(directory, "*.json").OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    profiles.Add(LoadFile(path));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    AppLog.Write($"ゲームタイトル設定を読み込めませんでした: {Path.GetFileName(path)} ({exception.Message})");
                }
            }

            return profiles
                .OrderBy(profile => profile.Order)
                .ThenBy(profile => profile.DisplayName, StringComparer.CurrentCulture)
                .ToList();
        }

        public static GameControllerProfile LoadFile(string path)
        {
            string json = File.ReadAllText(path);
            GameControllerProfile? profile = JsonSerializer.Deserialize<GameControllerProfile>(json, JsonOptions);
            if (profile is null || string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.DisplayName))
            {
                throw new InvalidDataException("id と displayName を指定してください。");
            }

            profile.Buttons ??= new List<ControllerButtonAssignment>();
            return profile;
        }

        public static GameControllerProfile? FindById(string? id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            return Profiles.FirstOrDefault(profile => string.Equals(profile.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// プロジェクトのタイトルを探す。
        /// GameTitleId が無い古い設定ファイルはタイトル名で探す。
        /// （VisionCheck からも使うため、GameSettings には依存させない）
        /// </summary>
        public static GameControllerProfile? Find(string? gameTitleId, string? gameTitle)
        {
            return FindById(gameTitleId)
                ?? Profiles.FirstOrDefault(profile => string.Equals(profile.DisplayName, gameTitle, StringComparison.CurrentCultureIgnoreCase));
        }
    }
}
