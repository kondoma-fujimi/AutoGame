using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using AutoGameApprication.EggHatching;

namespace AutoGameApprication
{
    /// <summary>Discord への知らせの設定。Webhook の URL は伏せて表示し、ユーザーごとに暗号化して保存する。</summary>
    public partial class NotificationSettingsWindow : Window
    {
        private NotificationSettings _settings;
        private readonly Dictionary<string, TextBox> _userBoxes = new();
        private readonly DispatcherTimer _botStateTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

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
            BotEnabledCheckBox.IsChecked = _settings.BotEnabled;
            ConsoleUserSettings users = ConsoleUserSettings.Load();
            foreach (string software in ConsoleUserSettings.Software)
            {
                var box = new TextBox { Text = users.UserOf(software), MaxLength = 20, Margin = new Thickness(4, 2, 0, 2) };
                AutomationProperties.SetName(box, $"{software} のユーザー");
                var label = new TextBlock { Text = $"{software}：", Width = 110, VerticalAlignment = VerticalAlignment.Center };
                var row = new DockPanel();
                row.Children.Add(label);
                row.Children.Add(box);
                UsersPanel.Children.Add(row);
                _userBoxes[software] = box;
            }

            GameComboBox.ItemsSource = ConsoleUserSettings.Games;
            GameComboBox.SelectedItem = users.Game;
            ShowSaved();
            _botStateTimer.Tick += (_, _) => ShowBotState();
            _botStateTimer.Start();
            Closed += (_, _) => _botStateTimer.Stop();
        }

        private void ShowSaved()
        {
            SavedWebhookText.Text = $"保存済みの URL: {_settings.MaskedWebhook}";
            ShowBotState();
        }

        private void ShowBotState() =>
            BotStateText.Text = $"トークン: {(_settings.HasBotToken ? "••••••••（保存済み）" : "（未設定）")}　Bot: {DiscordBot.Instance.State}";

        /// <summary>入れた Bot のトークン（空なら null）。形が違えば説明を出して false。</summary>
        private bool TryReadBotToken(out string? token)
        {
            token = BotTokenPasswordBox.Password.Trim();
            if (token.Length == 0)
            {
                token = null;
                return true;
            }

            if (!NotificationSettings.IsBotToken(token))
            {
                ResultText.Text = "Bot のトークンではないようです。開発者ページの「Bot」の「Reset Token」で出した、「.」が 2 つ入った長い文字を貼ってください。";
                return false;
            }

            return true;
        }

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
            if (!TryReadEnteredUrl(out string? url) || !TryReadUserId(out string userId) || !TryReadBotToken(out string? botToken))
            {
                return;
            }

            if (BotEnabledCheckBox.IsChecked == true && userId.Length == 0)
            {
                ResultText.Text = "Bot で指示を受けるには、「自分のユーザー ID」が要ります（ほかの人の指示を受けないため）。";
                return;
            }

            if (BotEnabledCheckBox.IsChecked == true && botToken is null && !_settings.HasBotToken)
            {
                ResultText.Text = "Bot で指示を受けるには、Bot のトークンを貼ってください。";
                return;
            }

            try
            {
                if (botToken is not null)
                {
                    _settings.SetBotToken(botToken);
                }

                _settings.BotEnabled = BotEnabledCheckBox.IsChecked == true;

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
                new ConsoleUserSettings
                {
                    Users = _userBoxes.ToDictionary(item => item.Key, item => ConsoleUserSettings.Clean(item.Value.Text) ?? string.Empty),
                    Game = GameComboBox.SelectedItem as string ?? ConsoleUserSettings.Games[0]
                }.Save();
                WebhookPasswordBox.Clear();
                BotTokenPasswordBox.Clear();
                _ = DiscordBot.Instance.RestartAsync();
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

        private void ClearBotButton_Click(object sender, RoutedEventArgs e)
        {
            _settings.SetBotToken(null);
            _settings.BotEnabled = false;
            BotEnabledCheckBox.IsChecked = false;
            _settings.Save();
            BotTokenPasswordBox.Clear();
            _ = DiscordBot.Instance.RestartAsync();
            ShowSaved();
            ResultText.Text = "Bot のトークンを消しました。";
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
    }
}
