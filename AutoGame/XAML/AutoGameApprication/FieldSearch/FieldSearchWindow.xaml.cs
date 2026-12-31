using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.EggHatching;
using AutoGameApprication.Navigation;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>フィールドのポケモンを見張り、色違い候補が見えたら操作を止めて知らせる画面。</summary>
    public partial class FieldSearchWindow : Window
    {
        private const string NoRoute = "操作しない（見張るだけ）";

        private readonly MainWindow _mainWindow;
        private readonly Func<SwitchController?> _controllerAccessor;
        private readonly Func<bool> _isAutomationRunning;
        private readonly DispatcherTimer _soundTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
        private CancellationTokenSource? _cancellation;
        private int _soundsLeft;

        /// <summary>ルートを再生して Switch を操作している間は true（見張るだけの時は false）。</summary>
        public bool IsPlayingRoute { get; private set; }

        public FieldSearchWindow(MainWindow mainWindow, Func<SwitchController?> controllerAccessor, Func<bool> isAutomationRunning)
        {
            _mainWindow = mainWindow;
            _controllerAccessor = controllerAccessor;
            _isAutomationRunning = isAutomationRunning;
            InitializeComponent();
            _soundTimer.Tick += (_, _) =>
            {
                SystemSounds.Exclamation.Play();
                if (--_soundsLeft <= 0)
                {
                    _soundTimer.Stop();
                }
            };
            Loaded += (_, _) => LoadChoices();
            // 「移動」の画面でルートを足した後に戻ってきた時も、一覧に出す。
            Activated += (_, _) =>
            {
                if (_cancellation is null)
                {
                    LoadChoices();
                }
            };
            Closed += (_, _) =>
            {
                _soundTimer.Stop();
                _cancellation?.Cancel();
            };
        }

        public static string ImageFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AutoGame", "FieldSearch");

        private void LoadChoices()
        {
            string? target = (TargetComboBox.SelectedItem as FieldTarget)?.Name;
            List<FieldTarget> targets = FieldTarget.LoadAll(FieldTarget.DefaultFolder, message => AppLog.Write($"[色違い探し] {message}"));
            TargetComboBox.ItemsSource = targets;
            TargetComboBox.SelectedItem = targets.FirstOrDefault(item => item.Name == target) ?? targets.FirstOrDefault();
            StartButton.IsEnabled = targets.Count > 0;
            if (targets.Count == 0)
            {
                StatusText.Text = $"AI のファイルがありません。{FieldTarget.DefaultFolder} に置いてください。";
            }

            string? route = RouteComboBox.SelectedItem as string;
            var routes = new List<string> { NoRoute };
            routes.AddRange(_mainWindow.Settings.Navigation.Routes.Select(item => item.Name));
            RouteComboBox.ItemsSource = routes;
            RouteComboBox.SelectedItem = route is not null && routes.Contains(route) ? route : NoRoute;
        }

        private async void StartButton_Click(object sender, RoutedEventArgs e)
        {
            if (_cancellation is not null || TargetComboBox.SelectedItem is not FieldTarget target)
            {
                return;
            }

            MovementRoute? route = RouteComboBox.SelectedItem is string name && name != NoRoute
                ? _mainWindow.Settings.Navigation.FindRoute(name)
                : null;
            SwitchController? controller = null;
            int repeat = 0;
            try
            {
                if (route is not null)
                {
                    if (!int.TryParse(RepeatTextBox.Text, out repeat) || repeat < 1)
                    {
                        throw new InvalidOperationException("くり返す回数には 1 以上の数字を入れてください。");
                    }

                    if (_isAutomationRunning())
                    {
                        throw new InvalidOperationException("自動孵化が動いています。止めてから始めてください。");
                    }

                    controller = _controllerAccessor() ?? throw new InvalidOperationException("コントローラーが未接続です。ゲーム操作画面の「Pad」で接続してください。");
                }

                _mainWindow.EnsureCapturing();
            }
            catch (Exception exception)
            {
                MessageText.Text = exception.Message;
                return;
            }

            using var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            IsPlayingRoute = route is not null;
            _soundTimer.Stop();
            SetRunning(true);
            string message;
            ShinyFound? found = null;
            try
            {
                (found, message) = await Task.Run(() => Search(target, route, controller, repeat, cancellation.Token));
            }
            catch (OperationCanceledException)
            {
                message = "停止しました。";
            }
            catch (Exception exception)
            {
                message = $"止まりました: {exception.Message}";
                DiscordWebhookNotifier.Instance.NotifyFieldSearch(false, message, null);
            }
            finally
            {
                _cancellation = null;
                IsPlayingRoute = false;
            }

            AppLog.Write($"[色違い探し] {message}");
            SetRunning(false);
            MessageText.Text = message;
            StatusText.Text = "停止中";
            if (found is not null)
            {
                ShowFound(found, message);
            }
        }

        /// <summary>見張りとルートの再生を同時に動かす。先に終わった方に合わせて、もう片方も止める。</summary>
        private (ShinyFound? Found, string Message) Search(FieldTarget target, MovementRoute? route, SwitchController? controller, int repeat, CancellationToken cancellationToken)
        {
            using var watch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var play = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var watcher = new FieldWatcher(target, _mainWindow.TryCopyLatestFrame, ImageFolder);
            watcher.StatusChanged += ShowStatus;
            using var ready = new ManualResetEventSlim();
            watcher.Ready += ready.Set;
            // 見張りがエラーで終わった時も、見えていないまま操作を続けない。
            Task<ShinyFound> watching = Task.Run(() =>
            {
                try
                {
                    return watcher.Run(play.Cancel, watch.Token);
                }
                finally
                {
                    play.Cancel();
                }
            });

            Exception? routeError = null;
            bool finished = false;
            if (route is not null)
            {
                try
                {
                    // 見張れるようになってから操作を始める（準備の間に通り過ぎないように）。
                    ready.Wait(play.Token);
                    PlayRoute(route, controller!, repeat, play.Token);
                    finished = true;
                }
                catch (OperationCanceledException)
                {
                    // 色違い候補が見えたか、止められた。
                }
                catch (Exception exception)
                {
                    routeError = exception;
                }

                if (finished || routeError is not null)
                {
                    watch.Cancel();
                }
            }

            try
            {
                ShinyFound found = watching.GetAwaiter().GetResult();
                return (found, $"色違いらしい{found.Name}が見えました！{(route is null ? "" : "操作を止めました。")}画面を確かめてください。");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (routeError is not null)
                {
                    throw new InvalidOperationException($"ルート「{route!.Name}」の再生で止まりました。{routeError.Message}", routeError);
                }

                string done = $"ルート「{route!.Name}」を {repeat} 回くり返しました。色違いらしい{target.Name}は見えませんでした。";
                DiscordWebhookNotifier.Instance.NotifyFieldSearch(false, done, null);
                return (null, done);
            }
        }

        private void PlayRoute(MovementRoute route, SwitchController controller, int repeat, CancellationToken cancellationToken)
        {
            using TemplateVisionAnalyzer? analyzer = TemplateVisionAnalyzer.TryLoadDefault(out string? error);
            if (analyzer is null)
            {
                AppLog.Write($"[色違い探し] 画面判定テンプレートを読み込めませんでした（{error}）。");
            }

            var runner = new NavigationRunner(controller, _mainWindow.TryCopyLatestFrame, analyzer, _mainWindow.Settings.Navigation,
                _mainWindow.ControllerProfile, message => AppLog.Write($"[色違い探し] {message}"));
            NavigationRunner.RunWithAutomaticMode(controller, () =>
            {
                for (int count = 1; count <= repeat; count++)
                {
                    AppLog.Write($"[色違い探し] {count} / {repeat} 回目");
                    runner.PlayRoute(route, cancellationToken);
                }
            });
        }

        private void ShowStatus(FieldWatchStatus status) => Dispatcher.BeginInvoke(() =>
        {
            if (_cancellation is null)
            {
                return;
            }

            StatusText.Text = status.OnField
                ? $"見張り中：今 {status.Visible} 匹見えています（{status.Checked} 枚確認、1 枚 {status.Milliseconds:F0} ミリ秒）"
                : $"見張り中：フィールドの画面ではないので待っています（{status.Checked} 枚確認）";
        });

        private void ShowFound(ShinyFound found, string message)
        {
            if (found.ImagePath is { } path)
            {
                try
                {
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.UriSource = new Uri(path);
                    image.EndInit();
                    FoundImage.Source = image;
                    FoundImage.Visibility = Visibility.Visible;
                }
                catch (Exception exception) when (exception is IOException or NotSupportedException)
                {
                    AppLog.Write($"[色違い探し] 画像を表示できませんでした: {exception.Message}");
                }
            }

            DiscordWebhookNotifier.Instance.NotifyFieldSearch(true, message, found.ImagePath);
            if (SoundCheckBox.IsChecked == true)
            {
                _soundsLeft = 20;
                SystemSounds.Exclamation.Play();
                _soundTimer.Start();
            }

            Activate();
        }

        private void SetRunning(bool running)
        {
            StartButton.IsEnabled = !running;
            StopButton.IsEnabled = running;
            TargetComboBox.IsEnabled = RouteComboBox.IsEnabled = RepeatTextBox.IsEnabled = !running;
            if (running)
            {
                MessageText.Text = string.Empty;
                StatusText.Text = "準備しています…";
                FoundImage.Visibility = Visibility.Collapsed;
            }
        }

        private void StopButton_Click(object sender, RoutedEventArgs e) => Stop();

        public void Stop() => _cancellation?.Cancel();

        private void NotifyButton_Click(object sender, RoutedEventArgs e) =>
            new NotificationSettingsWindow { Owner = this }.ShowDialog();
    }
}
