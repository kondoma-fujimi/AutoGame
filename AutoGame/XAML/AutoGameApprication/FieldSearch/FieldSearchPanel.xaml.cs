using System.IO;
using System.Runtime.ExceptionServices;
using System.Media;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Dataset;
using AutoGameApprication.EggHatching;
using AutoGameApprication.Navigation;
using AutoGameApprication.PokemonData;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>色違い探しがどう終わったか。</summary>
    public enum FieldSearchEnd
    {
        /// <summary>くり返しが終わったか、頼まれて切りのいい所で止まった。</summary>
        Finished,

        /// <summary>途中で止められた。</summary>
        Canceled,

        /// <summary>色違い候補が出た。</summary>
        Shiny,

        /// <summary>続けられずに止まった（戦闘中のままのこともある）。</summary>
        Error
    }

    /// <summary>AUTO 画面の中の「フィールドの色違い探し」。見張って、色違い候補が見えたら操作を止めて知らせる。</summary>
    public partial class FieldSearchPanel : UserControl
    {
        private const string IslandOperation = "湖の小島をくり返す（ピクニックの場所と波打ちぎわを往復する）";
        private const int PartySize = 6;

        /// <summary>選べるボール。マスターボールはまちがえて使わないように入れない。</summary>
        private static readonly string[] Balls =
        [
            "モンスターボール", "スーパーボール", "ハイパーボール", "プレミアボール", "ネットボール", "ダイブボール", "ダークボール",
            "タイマーボール", "クイックボール", "リピートボール", "ゴージャスボール", "ヒールボール", "ネストボール", "オシャレボール"
        ];

        private const long MinFreeBytes = 10L * 1024 * 1024 * 1024;
        private const string NoOperation = "操作しない（見張るだけ）";

        private readonly DispatcherTimer _soundTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
        private MainWindow _mainWindow = null!;
        private Func<SwitchController> _ensureController = null!;
        private CancellationTokenSource? _cancellation;
        private int _soundsLeft;
        private volatile string _progress = string.Empty;
        private bool _reportWritten;
        private string _otherShinies = string.Empty;

        public FieldSearchPanel()
        {
            InitializeComponent();
            _soundTimer.Tick += (_, _) =>
            {
                SystemSounds.Exclamation.Play();
                if (--_soundsLeft <= 0)
                {
                    _soundTimer.Stop();
                }
            };
        }

        /// <summary>Switch を操作している間は true（見張るだけの時は false）。</summary>
        public bool IsOperating { get; private set; }

        public bool IsRunning => _cancellation is not null;

        /// <summary>始めた時と終わった時に呼ぶ。</summary>
        public event Action? RunningChanged;

        private FieldSearchSettings Settings => _mainWindow.Settings.FieldSearch ??= new FieldSearchSettings();

        /// <summary>終わった後に、画面のスレッドで呼ぶ。</summary>
        public event Action<FieldSearchEnd, string>? Finished;

        /// <summary>色違い候補が見えたか、戦闘の相手が色違いだった（この実行の間）。</summary>
        public bool ShinySeen => _shinySeen;

        private volatile bool _shinySeen;
        private volatile bool _stopAtBoundary;
        private bool _writeReportFirst;

        /// <summary>今の画面の選び方と、最後の結果の文。</summary>
        public string LastMessage => MessageText.Text;

        /// <summary>切りのいい所で止まるよう頼む。見張るだけの時は、すぐ止める。</summary>
        public void RequestStopAtBoundary()
        {
            _stopAtBoundary = true;
            if (!IsOperating)
            {
                _cancellation?.Cancel();
            }
        }

        public void CancelStopRequest() => _stopAtBoundary = false;

        /// <summary>今の設定のまま始める。始められなければ、そのわけを返す。</summary>
        /// <param name="writeReport">始める前にゲームのレポートを書くか。書けなければ、始めずに止まる。</param>
        public string? TryStart(bool writeReport)
        {
            if (TargetComboBox.SelectedItem is not FieldTarget)
            {
                return "AI のファイルがありません。";
            }

            if (OperationComboBox.SelectedItem as string == NoOperation)
            {
                return $"「見張る間の操作」が「{NoOperation}」になっています。アプリで操作を選んでください。";
            }

            if (CatchCheckBox.IsChecked == true && !Settings.Party.Any(name => name.Length > 0))
            {
                return "「手持ち」に、捕まえるためのポケモンが選ばれていません。アプリで選んでください。";
            }

            _writeReportFirst = writeReport;
            try
            {
                StartButton_Click(this, new RoutedEventArgs());
            }
            finally
            {
                _writeReportFirst = false;
            }

            return IsRunning ? null : MessageText.Text;
        }

        public void Attach(MainWindow mainWindow, Func<SwitchController> ensureController)
        {
            _mainWindow = mainWindow;
            _ensureController = ensureController;
        }

        public void LoadFromSettings()
        {
            RepeatTextBox.Text = Math.Max(0, Settings.Repeat).ToString();
            SoundCheckBox.IsChecked = Settings.Sound;
            KeepImagesCheckBox.IsChecked = Settings.KeepImages;
            CatchCheckBox.IsChecked = Settings.CatchShiny;
            BallComboBox.ItemsSource = Balls.Contains(Settings.Ball) ? Balls : Balls.Append(Settings.Ball).ToArray();
            BallComboBox.SelectedItem = Settings.Ball;
            ShowParty();
            LoadChoices(Settings.Target, Settings.Operation);
        }

        public void ApplyToSettings()
        {
            Settings.Target = (TargetComboBox.SelectedItem as FieldTarget)?.Name ?? Settings.Target;
            Settings.Operation = OperationComboBox.SelectedItem as string ?? string.Empty;
            Settings.Sound = SoundCheckBox.IsChecked == true;
            Settings.KeepImages = KeepImagesCheckBox.IsChecked == true;
            Settings.CatchShiny = CatchCheckBox.IsChecked == true;
            Settings.Ball = BallComboBox.SelectedItem as string ?? Settings.Ball;
            if (int.TryParse(RepeatTextBox.Text, out int repeat) && repeat >= 0)
            {
                Settings.Repeat = repeat;
            }
        }

        /// <summary>一覧を読み直す。「移動」の画面でルートを足した後に戻ってきた時も出るように、選んだものは残す。</summary>
        public void RefreshChoices()
        {
            if (!IsRunning)
            {
                LoadChoices((TargetComboBox.SelectedItem as FieldTarget)?.Name ?? Settings.Target, OperationComboBox.SelectedItem as string);
            }
        }

        public static string ImageFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AutoGame", "FieldSearch");

        private void LoadChoices(string? target, string? operation)
        {
            List<FieldTarget> targets = FieldTarget.LoadAll(FieldTarget.DefaultFolder, message => AppLog.Write($"[色違い探し] {message}"));
            TargetComboBox.ItemsSource = targets;
            TargetComboBox.SelectedItem = targets.FirstOrDefault(item => item.Name == target) ?? targets.FirstOrDefault();
            StartButton.IsEnabled = targets.Count > 0;
            StatusText.Text = targets.Count > 0 ? "停止中" : $"AI のファイルがありません。{FieldTarget.DefaultFolder} に置いてください。";

            var operations = new List<string> { IslandOperation, NoOperation };
            operations.AddRange(_mainWindow.Settings.Navigation.Routes.Select(item => item.Name));
            OperationComboBox.ItemsSource = operations;
            OperationComboBox.SelectedItem = operation is not null && operations.Contains(operation) ? operation : IslandOperation;
        }

        private async void StartButton_Click(object sender, RoutedEventArgs e)
        {
            if (IsRunning || TargetComboBox.SelectedItem is not FieldTarget target)
            {
                return;
            }

            string operation = OperationComboBox.SelectedItem as string ?? NoOperation;
            bool writeReport = _writeReportFirst;
            // 見張りから捕まえる操作に移る間に戦闘になることもあるので、始めから終わりまで 1 つで見続ける。
            using EncounterMonitor? encounters = operation == NoOperation ? null : new EncounterMonitor(_mainWindow.TryCopyLatestFrame);
            Action<CancellationToken>? operate = null;
            Func<ShinyFound, CancellationToken, bool>? capture = null;
            try
            {
                if (operation != NoOperation)
                {
                    if (!int.TryParse(RepeatTextBox.Text, out int repeat) || repeat < 0)
                    {
                        throw new InvalidOperationException("くり返す回数には 0 以上の数字を入れてください。0 なら見つかるまで続けます。");
                    }

                    // 未接続ならここでつなぐ。
                    SwitchController controller = _ensureController();
                    operate = token => Operate(target, operation, controller, encounters!, repeat, writeReport, token);
                    if (CatchCheckBox.IsChecked == true)
                    {
                        capture = (seen, token) => CatchFound(target, seen, controller, encounters!, token);
                    }
                }

                _mainWindow.EnsureCapturing();
                if (!_mainWindow.IsCapturing)
                {
                    throw new InvalidOperationException("映像がありません。ゲーム操作画面の「Capture board」でキャプチャボードに接続してください。");
                }
            }
            catch (Exception exception)
            {
                MessageText.Text = exception.Message;
                return;
            }

            ApplyToSettings();
            Keyboard.ClearFocus();
            using var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            _shinySeen = false;
            _stopAtBoundary = false;
            FieldSearchEnd end = FieldSearchEnd.Finished;
            IsOperating = operate is not null;
            _progress = string.Empty;
            _soundTimer.Stop();
            SetRunning(true);
            string message;
            bool metShiny = false;
            ShinyFound? found = null;
            using GameplayRecorder? recorder = operate is not null && Settings.KeepImages ? StartRecording() : null;
            try
            {
                (found, message) = await Task.Run(() => Search(target, operation, operate, capture, cancellation.Token));
            }
            catch (OperationCanceledException)
            {
                message = "停止しました。";
                end = _stopAtBoundary && operate is null ? FieldSearchEnd.Finished : FieldSearchEnd.Canceled;
            }
            catch (ShinyOpponentException exception)
            {
                message = exception.Message;
                metShiny = true;
            }
            catch (Exception exception)
            {
                message = $"止まりました: {exception.Message}";
                end = FieldSearchEnd.Error;
                DiscordWebhookNotifier.Instance.NotifyFieldSearch(false, message, null);
            }
            finally
            {
                _cancellation = null;
                IsOperating = false;
            }

            AppLog.Write($"[色違い探し] {message}");
            SetRunning(false);
            MessageText.Text = message;
            StatusText.Text = "停止中";
            if (found is not null)
            {
                ShowFound(found, message);
            }
            else if (metShiny)
            {
                Alarm(message, null);
            }

            end = found is not null || metShiny || _shinySeen ? FieldSearchEnd.Shiny : end;
            // 後片付け（画像を残すのを閉じるなど）が済んでから、次の操作を始められるようにする。
            _ = Dispatcher.BeginInvoke(() => Finished?.Invoke(end, message));
        }

        /// <summary>画面と操作を残し始める。残せなくても、色違い探しは続ける。</summary>
        private GameplayRecorder? StartRecording()
        {
            try
            {
                string folder = Path.GetFullPath(_mainWindow.OutputDirectory);
                if (Path.GetPathRoot(folder) is { Length: > 0 } root && !root.StartsWith(@"\\", StringComparison.Ordinal) &&
                    new DriveInfo(root).AvailableFreeSpace < MinFreeBytes)
                {
                    AppLog.Write("[色違い探し] ディスクの空きが 10GB より少ないので、学習用の画像は残しません。");
                    return null;
                }

                var options = new GameplayRecordingOptions { FramesPerSecond = 1, Width = 1280, Height = 720 };
                var recorder = new GameplayRecorder(folder, GameplayLabels.Default, options, _mainWindow.TryCopyLatestFrame, _mainWindow.Settings);
                recorder.Start();
                return recorder;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"[色違い探し] 学習用の画像を残せません: {exception.Message}");
                return null;
            }
        }

        /// <summary>見張りと操作を同時に動かす。先に終わった方に合わせて、もう片方も止める。</summary>
        private (ShinyFound? Found, string Message) Search(FieldTarget target, string operation, Action<CancellationToken>? operate, Func<ShinyFound, CancellationToken, bool>? capture, CancellationToken cancellationToken)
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
                    return watcher.Run(() =>
                    {
                        _shinySeen = true;
                        play.Cancel();
                    }, watch.Token);
                }
                finally
                {
                    play.Cancel();
                }
            });

            Exception? operationError = null;
            bool finished = false;
            if (operate is not null)
            {
                try
                {
                    // 見張れるようになってから操作を始める（準備の間に通り過ぎないように）。
                    ready.Wait(play.Token);
                    operate(play.Token);
                    finished = true;
                }
                catch (OperationCanceledException)
                {
                    // 色違い候補が見えたか、止められた。
                }
                catch (Exception exception)
                {
                    operationError = exception;
                }

                if (finished || operationError is not null)
                {
                    watch.Cancel();
                }
            }

            try
            {
                ShinyFound found = watching.GetAwaiter().GetResult();
                _shinySeen = true;
                if (capture is not null)
                {
                    return (found, CatchAndDescribe(found, capture, cancellationToken));
                }

                return (found, $"色違いらしい{found.Name}が見えました！{(operate is null ? "" : "操作を止めました。")}画面を確かめてください。");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (operationError is ShinyOpponentException)
                {
                    ExceptionDispatchInfo.Throw(operationError);
                }

                if (operationError is not null)
                {
                    throw new InvalidOperationException($"「{operation}」の操作で止まりました。{operationError.Message}", operationError);
                }

                if (_stopAtBoundary)
                {
                    return (null, $"頼まれたので、切りのいい所で止めました（{_progress}）。色違いらしい{target.Name}は見えませんでした。");
                }

                string done = $"「{operation}」のくり返しが終わりました（{_progress}）。色違いらしい{target.Name}は見えませんでした。";
                DiscordWebhookNotifier.Instance.NotifyFieldSearch(false, done, null);
                return (null, done);
            }
        }

        /// <summary>見えたことを先に知らせてから捕まえる。捕まえられなくても、見えたことは失わないように、結果の文を返す。</summary>
        private string CatchAndDescribe(ShinyFound found, Func<ShinyFound, CancellationToken, bool> capture, CancellationToken cancellationToken)
        {
            string seen = $"色違いらしい{found.Name}が見えました！";
            string Retry() => _otherShinies + (_reportWritten ? "見えた直後にレポートを書いてあります。やり直す時は、レポートを書かずにゲームを再起動してください。" : string.Empty);
            _reportWritten = false;
            _otherShinies = string.Empty;
            AppLog.Write($"[色違い探し] {seen}これから捕まえます。");
            DiscordWebhookNotifier.Instance.NotifyFieldSearch(true, seen + "これから捕まえます。", found.ImagePath);
            try
            {
                return capture(found, cancellationToken)
                    ? $"{seen}{found.Name}を捕まえました。色違いか、確かめてください。{_otherShinies}"
                    : $"{seen}近づけなかったので、捕まえられていません。画面を確かめてください。{Retry()}";
            }
            catch (OperationCanceledException)
            {
                return $"{seen}捕まえる途中で停止しました。画面を確かめてください。{Retry()}";
            }
            catch (Exception exception)
            {
                return $"{seen}捕まえる途中で止まりました。{exception.Message}{Retry()}";
            }
        }

        private bool CatchFound(FieldTarget target, ShinyFound found, SwitchController controller, EncounterMonitor encounters, CancellationToken cancellationToken)
        {
            using TemplateVisionAnalyzer analyzer = TemplateVisionAnalyzer.TryLoadDefault(out string? error)
                ?? throw new InvalidOperationException($"画面判定テンプレートを読み込めませんでした（{error}）。");
            bool caught = false;
            NavigationRunner.RunWithAutomaticMode(controller, () =>
            {
                using var catcher = new FieldCatcher(target, Settings.Ball, controller, _mainWindow.TryCopyLatestFrame, analyzer,
                    _mainWindow.Settings, _mainWindow.ControllerProfile, encounters, NotifyShinyMet, message => AppLog.Write($"[色違い探し] {message}"));
                try
                {
                    caught = catcher.Catch(found.Position, cancellationToken);
                }
                finally
                {
                    _reportWritten = catcher.ReportWritten;
                    _otherShinies = catcher.OtherShinies;
                }
            });
            return caught;
        }

        private void Operate(FieldTarget target, string operation, SwitchController controller, EncounterMonitor encounters, int repeat, bool writeReport, CancellationToken cancellationToken)
        {
            using TemplateVisionAnalyzer analyzer = TemplateVisionAnalyzer.TryLoadDefault(out string? error)
                ?? throw new InvalidOperationException($"画面判定テンプレートを読み込めませんでした（{error}）。");
            void Log(string message) => AppLog.Write($"[色違い探し] {message}");
            void StartRound(int count)
            {
                _progress = repeat == 0 ? $"{count} 回目" : $"{count} / {repeat} 回目";
                Log(_progress);
            }

            NavigationRunner.RunWithAutomaticMode(controller, () =>
            {
                if (writeReport)
                {
                    var steps = new HatchStepRunner(controller, _mainWindow.TryCopyLatestFrame, analyzer, WindowsOcrLabelReader.Shared,
                        _mainWindow.Settings, _mainWindow.ControllerProfile, Log);
                    steps.WriteReportOrStop(cancellationToken);
                }

                if (operation == IslandOperation)
                {
                    using var patrol = new IslandPatrol(controller, _mainWindow.TryCopyLatestFrame, analyzer, _mainWindow.Settings, _mainWindow.ControllerProfile, target.Name, encounters,
                        Settings.CatchShiny ? Settings.Ball : null, NotifyShinyMet, Log);
                    patrol.PrepareParty(Settings.Party.Where(name => name.Length > 0).ToList(), cancellationToken);
                    patrol.Run(repeat, StartRound, () => _stopAtBoundary, cancellationToken);
                    return;
                }

                MovementRoute route = _mainWindow.Settings.Navigation.FindRoute(operation)
                    ?? throw new InvalidOperationException($"ルート「{operation}」がありません。");
                var runner = new NavigationRunner(controller, _mainWindow.TryCopyLatestFrame, analyzer, _mainWindow.Settings.Navigation, _mainWindow.ControllerProfile, Log);
                for (int count = 1; (repeat == 0 || count <= repeat) && !(_stopAtBoundary && count > 1); count++)
                {
                    StartRound(count);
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

            string state = status.OnField ? $"今 {status.Visible} 匹見えています" : "フィールドの画面ではないので待っています";
            StatusText.Text = $"見張り中：{(_progress.Length > 0 ? _progress + "、" : "")}{state}（{status.Checked} 枚確認、1 枚 {status.Milliseconds:F0} ミリ秒）";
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

            Alarm(message, found.ImagePath);
        }

        private void NotifyShinyMet(string message)
        {
            _shinySeen = true;
            DiscordWebhookNotifier.Instance.NotifyFieldSearch(true, message, null);
        }

        /// <summary>色違い候補の結果を、Discord と音で知らせる。</summary>
        private void Alarm(string message, string? imagePath)
        {
            DiscordWebhookNotifier.Instance.NotifyFieldSearch(true, message, imagePath);
            if (SoundCheckBox.IsChecked == true)
            {
                _soundsLeft = 20;
                SystemSounds.Exclamation.Play();
                _soundTimer.Start();
            }

            Window.GetWindow(this)?.Activate();
        }

        /// <summary>手持ちの 6 つの欄。左クリックで選び、右クリックで空ける。</summary>
        private void ShowParty()
        {
            PartyPanel.Children.Clear();
            IReadOnlyList<PokemonEntry> candidates = PokemonDatabase.ForGame(_mainWindow.Settings.GameTitleId);
            for (int i = 0; i < PartySize; i++)
            {
                int slot = i;
                string name = slot < Settings.Party.Count ? Settings.Party[slot] : string.Empty;
                PokemonEntry? entry = candidates.FirstOrDefault(item => item.Name == name);
                var button = new Button
                {
                    Width = 40,
                    Height = 40,
                    Margin = new Thickness(0, 0, 4, 0),
                    Padding = new Thickness(1),
                    Content = entry?.Sprite is { } sprite ? new Image { Source = sprite } : name.Length > 0 ? name[..Math.Min(2, name.Length)] : "＋",
                    ToolTip = name.Length > 0 ? $"{slot + 1} 番目: {name}（クリックで選び直す、右クリックで空ける）" : $"{slot + 1} 番目に入れるポケモンを選ぶ"
                };
                AutomationProperties.SetName(button, $"手持ち{slot + 1} {name}".TrimEnd());
                button.Click += (_, _) =>
                {
                    var picker = new PokemonPickerWindow(candidates, entry, _mainWindow.Settings.GameTitle) { Owner = Window.GetWindow(this) };
                    if (picker.ShowDialog() == true && picker.SelectedPokemon is { } picked)
                    {
                        SetParty(slot, picked.Name);
                    }
                };
                button.MouseRightButtonUp += (_, _) => SetParty(slot, string.Empty);
                PartyPanel.Children.Add(button);
            }
        }

        private void SetParty(int slot, string name)
        {
            List<string> party = Settings.Party.Concat(Enumerable.Repeat(string.Empty, PartySize)).Take(PartySize).ToList();
            party[slot] = name;
            // 途中の空きは詰める（手持ちは上から順に入るため）。
            Settings.Party = party.Where(item => item.Length > 0).ToList();
            ShowParty();
        }

        private void SetRunning(bool running)
        {
            StartButton.IsEnabled = !running;
            StopButton.IsEnabled = running;
            TargetComboBox.IsEnabled = OperationComboBox.IsEnabled = RepeatTextBox.IsEnabled = KeepImagesCheckBox.IsEnabled =
                CatchCheckBox.IsEnabled = BallComboBox.IsEnabled = PartyPanel.IsEnabled = !running;
            RunningChanged?.Invoke();
            if (running)
            {
                MessageText.Text = string.Empty;
                StatusText.Text = "準備しています…";
                FoundImage.Visibility = Visibility.Collapsed;
            }
        }

        private void StopButton_Click(object sender, RoutedEventArgs e) => Stop();

        public void Stop()
        {
            _soundTimer.Stop();
            _cancellation?.Cancel();
        }

        private void NotifyButton_Click(object sender, RoutedEventArgs e) =>
            new NotificationSettingsWindow { Owner = Window.GetWindow(this) }.ShowDialog();
    }
}
