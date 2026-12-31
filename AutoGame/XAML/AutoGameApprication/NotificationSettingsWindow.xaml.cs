using System.Windows;
using AutoGameApprication.EggHatching;

namespace AutoGameApprication
{
    /// <summary>Discord への知らせの設定。Webhook の URL は伏せて表示し、ユーザーごとに暗号化して保存する。</summary>
    public partial class NotificationSettingsWindow : Window
    {
        private NotificationSettings _settings;

        public NotificationSettingsWindow()
        {
            InitializeComponent();
            _settings = NotificationSettings.Load();
            EnabledCheckBox.IsChecked = _settings.Enabled;
            OnShinyCheckBox.IsChecked = _settings.OnShiny;
            OnStopCheckBox.IsChecked = _settings.OnStop;
            OnCompletedCheckBox.IsChecked = _settings.OnCompleted;
            OnRetryCheckBox.IsChecked = _settings.OnRetry;
            HourlyCheckBox.IsChecked = _settings.Hourly;
            MentionUserIdTextBox.Text = _settings.MentionUserId;
            ShowSaved();
        }

        private void ShowSaved() => SavedWebhookText.Text = $"保存済みの URL: {_settings.MaskedWebhook}";

        /// <summary>入れた URL（空なら null）。形が違えば説明を出して false。</summary>
        private bool TryReadEnteredUrl(out string? url)
        {
            url = WebhookPasswordBox.Password.Trim();
            if (url.Length == 0)
            {
                url = null;
                return true;
            }

            if (!NotificationSettings.IsWebhookUrl(url))
            {
                ResultText.Text = "Discord の Webhook の URL ではないようです（https://discord.com/api/webhooks/ で始まる URL を貼ってください）。";
                return false;
            }

            return true;
        }

        /// <summary>入れたユーザー ID（空ならメンションなし）。形が違えば説明を出して false。</summary>
        private bool TryReadUserId(out string userId)
        {
            userId = MentionUserIdTextBox.Text.Trim();
            if (userId.Length == 0 || NotificationSettings.IsUserId(userId))
            {
                return true;
            }

            ResultText.Text = "ユーザー ID は 17〜20 桁の数字です（ユーザー名ではありません）。「ユーザーIDをコピー」でコピーしたものを貼ってください。";
            return false;
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (!TryReadEnteredUrl(out string? url) || !TryReadUserId(out string userId))
            {
                return;
            }

            try
            {
                if (url is not null)
                {
                    _settings.SetWebhook(url);
                }

                _settings.MentionUserId = userId;
                _settings.Enabled = EnabledCheckBox.IsChecked == true;
                _settings.OnShiny = OnShinyCheckBox.IsChecked == true;
                _settings.OnStop = OnStopCheckBox.IsChecked == true;
                _settings.OnCompleted = OnCompletedCheckBox.IsChecked == true;
                _settings.OnRetry = OnRetryCheckBox.IsChecked == true;
                _settings.Hourly = HourlyCheckBox.IsChecked == true;
                _settings.Save();
                WebhookPasswordBox.Clear();
                ShowSaved();
                ResultText.Text = _settings.Enabled && !_settings.HasWebhook
                    ? "保存しました。URL がまだ無いので、知らせは送られません。"
                    : "保存しました。";
            }
            catch (Exception exception)
            {
                ResultText.Text = $"保存できませんでした: {exception.Message}";
            }
        }

        private async void TestButton_Click(object sender, RoutedEventArgs e)
        {
            if (!TryReadEnteredUrl(out string? url) || !TryReadUserId(out string userId))
            {
                return;
            }

            url ??= _settings.GetWebhook();
            if (url is null)
            {
                ResultText.Text = "Webhook の URL を貼ってから押してください。";
                return;
            }

            ResultText.Text = "送っています…";
            ResultText.Text = await DiscordWebhookNotifier.SendTestAsync(url, userId);
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            _settings.SetWebhook(null);
            _settings.Enabled = false;
            EnabledCheckBox.IsChecked = false;
            _settings.Save();
            WebhookPasswordBox.Clear();
            ShowSaved();
            ResultText.Text = "URL を消しました。";
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
    }
}
