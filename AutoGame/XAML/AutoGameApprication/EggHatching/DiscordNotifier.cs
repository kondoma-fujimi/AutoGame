using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    /// <summary>
    /// Discord への知らせの設定。PC のユーザーごとの場所（%LOCALAPPDATA%\AutoGame\notification.json）に保存する。
    /// Webhook の URL は秘密の情報なので、Windows のユーザーごとの暗号化（DPAPI）で暗号化して保存する。
    /// プロジェクトファイル・リポジトリ・ログには残さない。
    /// </summary>
    public sealed class NotificationSettings
    {
        public bool Enabled { get; set; }
        public bool OnShiny { get; set; } = true;
        public bool OnStop { get; set; } = true;
        public bool OnCompleted { get; set; } = true;
        public bool OnRetry { get; set; }
        public bool Hourly { get; set; }

        /// <summary>暗号化した Webhook の URL（Base64）。</summary>
        public string EncryptedWebhook { get; set; } = string.Empty;

        /// <summary>Discord の Bot で指示（/状態・/停止・/次）を受けるか。</summary>
        public bool BotEnabled { get; set; }

        /// <summary>暗号化した Bot のトークン（Base64）。</summary>
        public string EncryptedBotToken { get; set; } = string.Empty;

        /// <summary>
        /// 知らせに付けるメンションの相手（Discord のユーザー ID）。空ならメンションを付けない。ログには出さない。
        /// Bot で指示を受けるのも、この人だけ（空なら Bot は動かさない）。
        /// </summary>
        public string MentionUserId { get; set; } = string.Empty;

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AutoGame.DiscordWebhook.v1");
        private static readonly byte[] BotEntropy = Encoding.UTF8.GetBytes("AutoGame.DiscordBot.v1");

        public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoGame", "notification.json");

        public static NotificationSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    return JsonSerializer.Deserialize<NotificationSettings>(File.ReadAllText(FilePath)) ?? new NotificationSettings();
                }
            }
            catch (Exception exception)
            {
                AppLog.Write($"通知の設定を読めませんでした: {exception.Message}");
            }

            return new NotificationSettings();
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }

        public bool HasWebhook => EncryptedWebhook.Length > 0;

        public string? GetWebhook()
        {
            if (!HasWebhook)
            {
                return null;
            }

            try
            {
                byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(EncryptedWebhook), Entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plain);
            }
            catch (Exception)
            {
                AppLog.Write("Discord の Webhook の URL を読めませんでした（別のユーザーや PC で保存した可能性があります）。入れ直してください。");
                return null;
            }
        }

        public void SetWebhook(string? url)
        {
            EncryptedWebhook = string.IsNullOrWhiteSpace(url)
                ? string.Empty
                : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(url.Trim()), Entropy, DataProtectionScope.CurrentUser));
        }

        public bool HasBotToken => EncryptedBotToken.Length > 0;

        public string? GetBotToken()
        {
            if (!HasBotToken)
            {
                return null;
            }

            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(EncryptedBotToken), BotEntropy, DataProtectionScope.CurrentUser));
            }
            catch (Exception)
            {
                AppLog.Write("Discord の Bot のトークンを読めませんでした（別のユーザーや PC で保存した可能性があります）。入れ直してください。");
                return null;
            }
        }

        public void SetBotToken(string? token)
        {
            EncryptedBotToken = string.IsNullOrWhiteSpace(token)
                ? string.Empty
                : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token.Trim()), BotEntropy, DataProtectionScope.CurrentUser));
        }

        /// <summary>Bot のトークンらしいか（「.」で区切った 3 つの部分）。Application ID や Public Key との貼り違いに気づくため。</summary>
        public static bool IsBotToken(string token) =>
            token.Trim().Split('.') is { Length: 3 } parts && token.Trim().Length >= 50 && parts.All(part => part.Length > 0);

        /// <summary>Discord の Webhook の URL らしいか（https://discord.com/api/webhooks/… など）。</summary>
        public static bool IsWebhookUrl(string url) =>
            Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            (uri.Host is "discord.com" or "discordapp.com" or "canary.discord.com" or "ptb.discord.com") &&
            uri.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.Ordinal);

        /// <summary>Discord のユーザー ID らしいか（17〜20 桁の数字。ユーザー名ではない）。</summary>
        public static bool IsUserId(string? id) => id is { Length: >= 17 and <= 20 } && id.All(char.IsAsciiDigit);

        /// <summary>画面に出す伏せた表示（URL そのものは出さない）。</summary>
        public string MaskedWebhook => HasWebhook ? "https://discord.com/api/webhooks/••••••••（保存済み）" : "（未設定）";
    }

    /// <summary>
    /// 自動孵化の様子を Discord の Webhook へ送る。送れなくても孵化は止めない（ログに出すだけ。URL はログに出さない）。
    /// 送る内容: 何が起きたか・工程・孵した数・時刻・その時のゲーム画面。PC のユーザー名やフォルダの場所は入れない。
    /// </summary>
    public sealed class DiscordWebhookNotifier : IHatchNotifier
    {
        public static DiscordWebhookNotifier Instance { get; } = new();

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

        public void Notify(HatchStatus status)
        {
            NotificationSettings settings = NotificationSettings.Load();
            if (!settings.Enabled || !ShouldSend(settings, status))
            {
                return;
            }

            string? url = settings.GetWebhook();
            if (url is null)
            {
                return;
            }

            // 孵化を待たせないよう、送るのは別のスレッドで行う。
            _ = Task.Run(async () =>
            {
                string result = await SendAsync(url, Describe(status), status.ImagePath, settings.MentionUserId);
                AppLog.Write(result);
            });
        }

        /// <summary>フィールドの色違い探しの知らせ。色違い候補が見えた時（shiny）か、止まった・終わった時に送る。</summary>
        public void NotifyFieldSearch(bool shiny, string reason, string? imagePath)
        {
            NotificationSettings settings = NotificationSettings.Load();
            if (!settings.Enabled || !(shiny ? settings.OnShiny : settings.OnStop) || settings.GetWebhook() is not { } url)
            {
                return;
            }

            string title = shiny ? "✨ フィールドで色違い候補が見えました！" : "👀 フィールドの色違い探しが止まりました";
            string content = $"**{title}**\n{reason}\n時刻: {DateTime.Now:yyyy-MM-dd HH:mm}";
            _ = Task.Run(async () => AppLog.Write(await SendAsync(url, content.Length > 1900 ? content[..1900] + "…" : content, imagePath, settings.MentionUserId)));
        }

        /// <summary>Discord から頼まれたことの結果。頼んだ人が待っているので、「知らせる時」の設定によらず送る。</summary>
        public void NotifyReply(string content)
        {
            NotificationSettings settings = NotificationSettings.Load();
            if (settings.Enabled && settings.GetWebhook() is { } url)
            {
                _ = Task.Run(async () => AppLog.Write(await SendAsync(url, content.Length > 1900 ? content[..1900] + "…" : content, null, settings.MentionUserId)));
            }
        }

        private static bool ShouldSend(NotificationSettings settings, HatchStatus status) => status.State switch
        {
            "completed" => settings.OnCompleted,
            "stopped" when status.Kind == "shiny" => settings.OnShiny,
            // Discord から頼んだことの結果なので、「止まった時」をオフにしていても知らせる。
            "stopped" when status.Kind == "missing" => true,
            "warning" when status.Kind == "switch" => true,
            "stopped" => settings.OnStop,
            "warning" when status.Kind is "shiny" or "shiny-place" => settings.OnShiny,
            "warning" => settings.OnStop,
            "retrying" => settings.OnRetry,
            "progress" => settings.Hourly,
            _ => false
        };

        private static string Describe(HatchStatus status)
        {
            string title = status.State switch
            {
                "completed" => "✅ 自動孵化が終わりました",
                "stopped" when status.Kind == "shiny" => "✨ 色違い候補が出ました！",
                "stopped" when status.Kind == "missing" => "🔍 親にするポケモンがボックスにいませんでした",
                "stopped" => "⚠️ 自動孵化が止まりました（確認が要ります）",
                "warning" when status.Kind == "shiny" => "✨ 色違い候補が出ました（逃がさずに残して、孵化を続けています）",
                "warning" when status.Kind == "shiny-place" => "📍 残した色違い候補の場所",
                "warning" when status.Kind == "switch" => "🔁 次のポケモンに切りかえました",
                "warning" => "👀 確かめてほしいことがあります（孵化は続けています）",
                "retrying" => "🔁 自動でやり直しています",
                "progress" => "⏱️ 自動孵化の経過",
                _ => "自動孵化"
            };
            var text = new StringBuilder();
            text.AppendLine($"**{title}**");
            if (status.Reason.Length > 0)
            {
                text.AppendLine(status.Reason);
            }

            if (status.Step.Length > 0)
            {
                text.AppendLine($"工程: {status.Step}");
            }

            text.AppendLine($"孵した数: {status.Hatched} 匹");
            if (status.Restarts > 0)
            {
                text.AppendLine($"町からのやり直し: {status.Restarts} 回");
            }

            text.Append($"時刻: {status.Time:yyyy-MM-dd HH:mm}");
            string content = text.ToString();
            return content.Length > 1900 ? content[..1900] + "…" : content;
        }

        /// <summary>「テスト送信」用。結果の文を返す（URL とユーザー ID は含めない）。</summary>
        public static Task<string> SendTestAsync(string url, string mentionUserId) =>
            SendAsync(url, $"**🧪 AutoGame のテスト送信です**\nこのチャンネルに自動孵化の知らせが届きます。\n時刻: {DateTime.Now:yyyy-MM-dd HH:mm}", null, mentionUserId);

        /// <summary>
        /// 送る中身（JSON）。ユーザー ID があれば、本文の頭にメンションを付け、その人だけに届くようにする。
        /// allowed_mentions で許すのはその人だけなので、本文に @everyone などが混ざっても、ほかの人には通知しない。
        /// </summary>
        internal static string BuildPayload(string content, string? mentionUserId) =>
            NotificationSettings.IsUserId(mentionUserId)
                ? JsonSerializer.Serialize(new
                {
                    content = $"<@{mentionUserId}> {content}",
                    allowed_mentions = new { parse = Array.Empty<string>(), users = new[] { mentionUserId } }
                })
                : JsonSerializer.Serialize(new { content, allowed_mentions = new { parse = Array.Empty<string>() } });

        private static async Task<string> SendAsync(string url, string content, string? imagePath, string? mentionUserId)
        {
            try
            {
                using var form = new MultipartFormDataContent();
                form.Add(new StringContent(BuildPayload(content, mentionUserId), Encoding.UTF8, "application/json"), "payload_json");
                byte[]? image = LoadImage(imagePath);
                if (image is not null)
                {
                    var file = new ByteArrayContent(image);
                    file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                    // ファイル名は決まった名前にする（PC のフォルダの場所を送らない）。
                    form.Add(file, "files[0]", "screen.jpg");
                }

                using HttpResponseMessage response = await Http.PostAsync(url, form);
                return response.IsSuccessStatusCode
                    ? "Discord に知らせを送りました。"
                    : $"Discord に知らせを送れませんでした（{(int)response.StatusCode} {response.ReasonPhrase}）。Webhook の URL を確かめてください。";
            }
            catch (Exception exception)
            {
                return $"Discord に知らせを送れませんでした（{exception.GetType().Name}）。ネットの接続と Webhook の URL を確かめてください。";
            }
        }

        /// <summary>画面の画像を JPEG にして小さくする（読めなければ null）。</summary>
        private static byte[]? LoadImage(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            try
            {
                using Mat image = Cv2.ImRead(path);
                if (image.Empty())
                {
                    return null;
                }

                Cv2.ImEncode(".jpg", image, out byte[] jpeg, new ImageEncodingParam(ImwriteFlags.JpegQuality, 85));
                return jpeg;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
