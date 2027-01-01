using System.IO;
using System.Text.Json;

namespace AutoGameApprication.EggHatching
{
    /// <summary>
    /// 本体の「ユーザーを選ぶ」画面で、ソフトごとにどのユーザーを選ぶか。名前か、左から何番目か（1～8）で指定する。
    /// 名前が入るので、プロジェクトファイルではなく、この PC のユーザーごとの設定に保存する。ログにも出さない。
    /// </summary>
    public sealed class ConsoleUserSettings
    {
        public const string HomeSoftware = "HOME";
        private const int MaxLength = 20;

        /// <summary>自動操作するゲーム。増やす時は、ここに足す（起動する操作は、ゲームごとに確かめてから）。</summary>
        public static readonly IReadOnlyList<string> Games = ["スカーレット", "バイオレット"];

        /// <summary>ユーザーを決められるソフト。</summary>
        public static readonly IReadOnlyList<string> Software = [HomeSoftware, .. Games];

        /// <summary>ソフトの名前 → 起動するユーザー。無いか空なら未設定。</summary>
        public Dictionary<string, string> Users { get; set; } = new();

        /// <summary>今使っているゲーム（HOME の後に起動し直すソフト）。</summary>
        public string Game { get; set; } = Games[0];

        public string UserOf(string software) => Users.GetValueOrDefault(software, string.Empty) ?? string.Empty;

        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoGame", "console_users.json");

        /// <summary>左から何番目かで指定していれば、その番号（0 から）。名前で指定していれば null。</summary>
        public static int? PositionOf(string user) =>
            user.Length == 1 && user[0] is >= '1' and <= '8' ? user[0] - '1' : null;

        /// <summary>入力を整える。使えなければ null。</summary>
        public static string? Clean(string? text)
        {
            string user = (text ?? string.Empty).Trim().Normalize(System.Text.NormalizationForm.FormKC);
            return user.Length <= MaxLength && !user.Any(char.IsControl) ? user : null;
        }

        public static ConsoleUserSettings Load()
        {
            var settings = new ConsoleUserSettings();
            try
            {
                if (File.Exists(FilePath))
                {
                    settings = JsonSerializer.Deserialize<ConsoleUserSettings>(File.ReadAllText(FilePath)) ?? settings;
                }
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                AppLog.Write($"Switch のユーザーの設定を読めませんでした（{exception.GetType().Name}）。");
            }

            settings.Users ??= new Dictionary<string, string>();
            settings.Game = Games.Contains(settings.Game) ? settings.Game : Games[0];
            return settings;
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }

        public static string Describe(string user) =>
            user.Length == 0 ? "（未設定）" : PositionOf(user) is { } position ? $"左から {position + 1} 番目" : user;

        /// <summary>Discord の「/ユーザー」。user が空なら、今の設定を返すだけ。</summary>
        public static string SetUserFromDiscord(string? software, string? user)
        {
            ConsoleUserSettings settings = Load();
            if (string.IsNullOrWhiteSpace(user))
            {
                return settings.DescribeAll();
            }

            if (software is null || !Software.Contains(software))
            {
                return "❌ 「ソフト」も選んでください。";
            }

            if (Clean(user) is not { Length: > 0 } cleaned)
            {
                return $"❌ ユーザー名は {MaxLength} 文字までです。名前の代わりに、左から何番目か（1〜8）でも指定できます。";
            }

            settings.Users[software] = cleaned;
            return settings.SaveAndDescribe();
        }

        /// <summary>Discord の「/ソフト」。game が空なら、今の設定を返すだけ。</summary>
        public static string SetGameFromDiscord(string? game)
        {
            ConsoleUserSettings settings = Load();
            if (game is null || !Games.Contains(game))
            {
                return settings.DescribeAll();
            }

            settings.Game = game;
            return settings.SaveAndDescribe();
        }

        private string SaveAndDescribe()
        {
            try
            {
                Save();
                return DescribeAll();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return $"⚠️ 保存できませんでした（{exception.GetType().Name}）。";
            }
        }

        private string DescribeAll() =>
            $"🎮 使うソフト: **{Game}**\n👤 起動するユーザー\n" + string.Join("\n", Software.Select(software => $"{software}: **{Describe(UserOf(software))}**"));
    }
}
