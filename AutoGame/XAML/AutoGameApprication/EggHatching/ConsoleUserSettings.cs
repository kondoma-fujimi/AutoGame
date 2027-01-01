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
        public const string GameSoftware = "スカーレット・バイオレット";
        private const int MaxLength = 20;

        /// <summary>Pokémon HOME を起動するユーザー。空なら未設定。</summary>
        public string Home { get; set; } = string.Empty;

        /// <summary>スカーレット・バイオレットを起動するユーザー。空なら未設定。</summary>
        public string Game { get; set; } = string.Empty;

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
            try
            {
                return File.Exists(FilePath)
                    ? JsonSerializer.Deserialize<ConsoleUserSettings>(File.ReadAllText(FilePath)) ?? new ConsoleUserSettings()
                    : new ConsoleUserSettings();
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                AppLog.Write($"Switch のユーザーの設定を読めませんでした（{exception.GetType().Name}）。");
                return new ConsoleUserSettings();
            }
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }

        public static string Describe(string user) =>
            user.Length == 0 ? "（未設定）" : PositionOf(user) is { } position ? $"左から {position + 1} 番目" : user;

        /// <summary>Discord の「/ユーザー」。user が空なら、今の設定を返すだけ。</summary>
        public static string SetFromDiscord(string? software, string? user)
        {
            ConsoleUserSettings settings = Load();
            if (!string.IsNullOrWhiteSpace(user))
            {
                if (software is not (HomeSoftware or GameSoftware))
                {
                    return "❌ 「ソフト」も選んでください。";
                }

                if (Clean(user) is not { Length: > 0 } cleaned)
                {
                    return $"❌ ユーザー名は {MaxLength} 文字までです。名前の代わりに、左から何番目か（1〜8）でも指定できます。";
                }

                if (software == HomeSoftware)
                {
                    settings.Home = cleaned;
                }
                else
                {
                    settings.Game = cleaned;
                }

                try
                {
                    settings.Save();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return $"⚠️ 保存できませんでした（{exception.GetType().Name}）。";
                }
            }

            return $"👤 起動するユーザー\n{HomeSoftware}: **{Describe(settings.Home)}**\n{GameSoftware}: **{Describe(settings.Game)}**";
        }
    }
}
