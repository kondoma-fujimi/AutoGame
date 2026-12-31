using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Layout;
using AutoGameApprication.Navigation;
using AutoGameApprication.EggHatching;
using AutoGameApprication.PokemonData;
using AutoGameApprication.Projects;
using AutoGameApprication.Recording;

namespace AutoGameApprication
{
    public partial class AutoGameWindow : Window, ISlotWindow
    {
        public LayoutSlot Slot => LayoutSlot.Auto;

        private readonly MainWindow _mainWindow;
        private readonly Func<SwitchController?> _controllerAccessor;
        private readonly Func<bool> _isFieldRouteRunning;
        private readonly DispatcherTimer _statusTimer;
        private CancellationTokenSource? _runCancellation;
        private HatchStepRunner? _runner;
        private volatile GameState _currentStep = GameState.FlyToTown;

        public bool IsRunning => _runCancellation is not null;

        public AutoGameWindow(
            MainWindow mainWindow,
            Func<SwitchController?> controllerAccessor, Func<bool> isFieldRouteRunning)
        {
            _mainWindow = mainWindow;
            _controllerAccessor = controllerAccessor;
            _isFieldRouteRunning = isFieldRouteRunning;
            InitializeComponent();
            _statusTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            _statusTimer.Tick += (_, _) => UpdateStatus();
            VideoRecorder.Failed += OnRecordingFailed;
            Closed += (_, _) =>
            {
                VideoRecorder.Failed -= OnRecordingFailed;
                StopAutomation();
                // 閉じたときも入力内容をプロジェクトの設定に残す（プロジェクトの保存時に一緒に保存される）
                ApplyToSettings();
            };
            // デバッグ画面で変えた「最初からやり直す」を、この画面に戻った時に見せ直す。
            Activated += (_, _) => ShowRepeatUntilShiny();
            LoadFromSettings();
            if (!HatchStatusReporter.Notifiers.Contains(DiscordWebhookNotifier.Instance))
            {
                HatchStatusReporter.Notifiers.Add(DiscordWebhookNotifier.Instance);
            }
        }

        private void NotifyButton_Click(object sender, RoutedEventArgs e)
        {
            new NotificationSettingsWindow { Owner = this }.ShowDialog();
        }

        private EggHatchSettings EggSettings => _mainWindow.Settings.EggHatch ??= new EggHatchSettings();

        /// <summary>
        /// プロジェクトの設定を画面に反映する。ゲームタイトルに出現するポケモンだけをリストに出す。
        /// 別のプロジェクトを開いたときにも呼ぶ。
        /// </summary>
        public void LoadFromSettings()
        {
            GameSettings settings = _mainWindow.Settings;
            EggHatchSettings egg = EggSettings;
            egg.Normalize();

            IReadOnlyList<PokemonEntry> candidates = PokemonDatabase.ForGame(settings.GameTitleId);
            GameTitleText.Text = $"{settings.GameTitle}（{candidates.Count}種）";
            MessageText.Text = PokemonDatabase.LoadError ?? string.Empty;

            foreach (ComboBox comboBox in PokemonComboBoxes)
            {
                comboBox.ItemsSource = candidates;
            }

            SelectPokemon(Parent1ComboBox, egg.Parent1);
            SelectPokemon(Parent2ComboBox, egg.Parent2);
            SelectPokemon(HatchComboBox, egg.Hatch);
            SelectPokemon(HatcherComboBox, egg.Hatcher);

            RefreshBoxLists(egg.BoxNames);
            SelectBox(Parent1BoxComboBox, egg.Parent1);
            SelectBox(Parent2BoxComboBox, egg.Parent2);
            SelectBox(HatchBoxComboBox, egg.Hatch);
            SelectBox(HatcherBoxComboBox, egg.Hatcher);
            EggLandingBoxComboBox.SelectedIndex = egg.EggLandingBoxIndex >= 0 && egg.EggLandingBoxIndex < egg.BoxNames.Count ? egg.EggLandingBoxIndex + 1 : 0;
            ShinyGenderComboBox.ItemsSource ??= ShinyGenderItems.Select(item => item.Label).ToList();
            ShinyGenderComboBox.SelectedIndex = Math.Max(0, Array.FindIndex(ShinyGenderItems, item => item.Value == egg.ShinyGender));
            SelectLanguage(Parent1LanguageComboBox, egg.Parent1);
            SelectLanguage(Parent2LanguageComboBox, egg.Parent2);

            DesiredCountTextBox.Text = egg.DesiredCount.ToString();
            ContinueAfterShinyCheckBox.IsChecked = egg.ContinueAfterShiny;
            ShowRepeatUntilShiny();
            RecordVideoCheckBox.IsChecked = egg.RecordVideo;
        }

        /// <summary>画面の入力内容をプロジェクトの設定に書き込む。</summary>
        public void ApplyToSettings()
        {
            EggHatchSettings egg = EggSettings;
            ReadSelection(Parent1ComboBox, Parent1BoxComboBox, egg.Parent1);
            ReadSelection(Parent2ComboBox, Parent2BoxComboBox, egg.Parent2);
            ReadSelection(HatchComboBox, HatchBoxComboBox, egg.Hatch);
            ReadSelection(HatcherComboBox, HatcherBoxComboBox, egg.Hatcher);
            egg.EggLandingBoxIndex = EggLandingBoxComboBox.SelectedIndex > 0 ? EggLandingBoxComboBox.SelectedIndex - 1 : -1;
            egg.ShinyGender = ShinyGenderComboBox.SelectedIndex is int gender && gender >= 0 && gender < ShinyGenderItems.Length
                ? ShinyGenderItems[gender].Value
                : Automation.Vision.PokemonGender.Unknown;
            ReadLanguage(Parent1LanguageComboBox, egg.Parent1);
            ReadLanguage(Parent2LanguageComboBox, egg.Parent2);
            egg.RecordVideo = RecordVideoCheckBox.IsChecked == true;
            egg.ContinueAfterShiny = ContinueAfterShinyCheckBox.IsChecked == true;
            if (int.TryParse(DesiredCountTextBox.Text.Trim(), out int desiredCount) && desiredCount > 0)
            {
                egg.DesiredCount = desiredCount;
            }
        }

        private bool _showingRepeatUntilShiny;

        /// <summary>
        /// 「タマゴが無くなったら最初からやり直す」はデバッグ画面と同じ設定（HatchStepSettings.RepeatUntilShiny）。
        /// どちらの画面で変えても同じ値になるよう、チェックを変えた時にすぐ書き込み、ApplyToSettings では書き込まない
        /// （デバッグ画面で変えた後に、この画面の古い表示で上書きしないため）。
        /// </summary>
        private void ShowRepeatUntilShiny()
        {
            _showingRepeatUntilShiny = true;
            try
            {
                RepeatUntilShinyCheckBox.IsChecked = (EggSettings.Steps ??= new HatchStepSettings()).RepeatUntilShiny;
            }
            finally
            {
                _showingRepeatUntilShiny = false;
            }
        }

        private void RepeatUntilShinyCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (_showingRepeatUntilShiny || !IsInitialized)
            {
                return;
            }

            (EggSettings.Steps ??= new HatchStepSettings()).RepeatUntilShiny = RepeatUntilShinyCheckBox.IsChecked == true;
        }

        private IEnumerable<ComboBox> PokemonComboBoxes => new[] { Parent1ComboBox, Parent2ComboBox, HatcherComboBox, HatchComboBox };

        private IEnumerable<ComboBox> BoxComboBoxes => new[] { Parent1BoxComboBox, Parent2BoxComboBox, HatcherBoxComboBox, HatchBoxComboBox };

        private static void SelectPokemon(ComboBox comboBox, PokemonBoxSelection selection)
        {
            var candidates = (IEnumerable<PokemonEntry>)comboBox.ItemsSource;
            PokemonEntry? entry = selection.DexNo > 0
                ? candidates.FirstOrDefault(item => item.DexNo == selection.DexNo)
                : candidates.FirstOrDefault(item => item.Name == selection.PokemonName);
            comboBox.SelectedItem = entry;
            if (entry is null)
            {
                // このゲームタイトルに出ないポケモンや、Debug の画面で入れたニックネームも名前は残しておく
                comboBox.Text = selection.PokemonName ?? string.Empty;
            }
        }

        private static readonly (string Label, Automation.Vision.PokemonGender Value)[] ShinyGenderItems =
        {
            ("指定なし", Automation.Vision.PokemonGender.Unknown),
            ("オス", Automation.Vision.PokemonGender.Male),
            ("メス", Automation.Vision.PokemonGender.Female)
        };

        private static readonly (string Label, Automation.Vision.NameLanguage Value)[] LanguageItems =
        {
            ("指定なし", Automation.Vision.NameLanguage.Unknown),
            ("日本", Automation.Vision.NameLanguage.Japanese),
            ("欧米(英語など)", Automation.Vision.NameLanguage.Latin),
            ("韓国", Automation.Vision.NameLanguage.Korean),
            ("中国・台湾", Automation.Vision.NameLanguage.Chinese)
        };

        private static void SelectLanguage(ComboBox comboBox, PokemonBoxSelection selection)
        {
            if (comboBox.ItemsSource is null)
            {
                comboBox.ItemsSource = LanguageItems.Select(item => item.Label).ToList();
            }

            int index = Array.FindIndex(LanguageItems, item => item.Value == selection.Language);
            comboBox.SelectedIndex = index < 0 ? 0 : index;
        }

        private static void ReadLanguage(ComboBox comboBox, PokemonBoxSelection selection)
        {
            int index = comboBox.SelectedIndex;
            selection.Language = index >= 0 && index < LanguageItems.Length ? LanguageItems[index].Value : Automation.Vision.NameLanguage.Unknown;
        }

        private static void SelectBox(ComboBox comboBox, PokemonBoxSelection selection)
        {
            var names = (List<string>)comboBox.ItemsSource;
            int index = selection.BoxIndex;
            if (index < 0 || index >= names.Count)
            {
                index = string.IsNullOrEmpty(selection.BoxName) ? -1 : names.IndexOf(selection.BoxName);
            }

            comboBox.SelectedIndex = index;
        }

        private void ReadSelection(ComboBox pokemonComboBox, ComboBox boxComboBox, PokemonBoxSelection selection)
        {
            PokemonEntry? entry = ResolvePokemon(pokemonComboBox);
            if (entry is not null)
            {
                selection.DexNo = entry.DexNo;
                selection.PokemonName = entry.Name;
            }
            else if (string.IsNullOrWhiteSpace(pokemonComboBox.Text))
            {
                selection.DexNo = 0;
                selection.PokemonName = string.Empty;
            }

            selection.BoxIndex = boxComboBox.SelectedIndex;
            selection.BoxName = boxComboBox.SelectedItem as string ?? string.Empty;
        }

        /// <summary>選択中、または入力された文字（名前・図鑑No.）に合うポケモンを返す。</summary>
        private static PokemonEntry? ResolvePokemon(ComboBox comboBox)
        {
            var candidates = (IEnumerable<PokemonEntry>)comboBox.ItemsSource;
            if (comboBox.SelectedItem is PokemonEntry selected &&
                (string.IsNullOrWhiteSpace(comboBox.Text) || comboBox.Text == selected.Name))
            {
                return selected;
            }

            return PokemonDatabase.Find(comboBox.Text, candidates);
        }

        private void RefreshBoxLists(List<string> boxNames)
        {
            foreach (ComboBox comboBox in BoxComboBoxes)
            {
                comboBox.ItemsSource = boxNames.ToList();
            }

            // タマゴの置き場は先頭に「自動」を置く（番号は 1 つずれる）。
            int landing = EggLandingBoxComboBox.SelectedIndex;
            EggLandingBoxComboBox.ItemsSource = new[] { "自動（空のボックスを探す）" }.Concat(boxNames).ToList();
            EggLandingBoxComboBox.SelectedIndex = landing >= 0 && landing <= boxNames.Count ? landing : 0;
        }

        private void PokemonComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is ComboBox comboBox)
            {
                UpdateSprite(comboBox);
            }
        }

        private void PokemonComboBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (sender is ComboBox comboBox && !comboBox.IsKeyboardFocusWithin)
            {
                CommitTypedPokemon(comboBox);
            }
        }

        private void PokemonComboBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && sender is ComboBox comboBox)
            {
                CommitTypedPokemon(comboBox);
            }
        }

        /// <summary>テキスト入力された名前・図鑑No.をリストの項目に確定させる。</summary>
        private void CommitTypedPokemon(ComboBox comboBox)
        {
            if (string.IsNullOrWhiteSpace(comboBox.Text))
            {
                comboBox.SelectedItem = null;
                UpdateSprite(comboBox);
                return;
            }

            PokemonEntry? entry = ResolvePokemon(comboBox);
            if (entry is null)
            {
                MessageText.Text = $"「{comboBox.Text}」は{_mainWindow.Settings.GameTitle}のポケモンに見つかりません。";
                return;
            }

            MessageText.Text = PokemonDatabase.LoadError ?? string.Empty;
            comboBox.SelectedItem = entry;
            comboBox.Text = entry.Name;
            UpdateSprite(comboBox);
        }

        private void UpdateSprite(ComboBox comboBox)
        {
            Image image = comboBox == Parent1ComboBox ? Parent1Sprite
                : comboBox == Parent2ComboBox ? Parent2Sprite
                : comboBox == HatcherComboBox ? HatcherSprite
                : HatchSprite;
            if (comboBox.SelectedItem is not PokemonEntry entry)
            {
                image.Source = null;
                return;
            }

            image.Source = entry.Sprite;
            if (entry.Sprite is null)
            {
                _ = DownloadSpriteForAsync(entry, image);
            }
        }

        private static async Task DownloadSpriteForAsync(PokemonEntry entry, Image image)
        {
            await PokemonDatabase.DownloadMissingSpritesAsync(new[] { entry }, CancellationToken.None);
            image.Source = entry.Sprite;
        }

        private void PickPokemonButton_Click(object sender, RoutedEventArgs e)
        {
            ComboBox comboBox = (sender as FrameworkElement)?.Tag switch
            {
                "Parent1" => Parent1ComboBox,
                "Parent2" => Parent2ComboBox,
                "Hatcher" => HatcherComboBox,
                _ => HatchComboBox
            };

            var candidates = (IReadOnlyList<PokemonEntry>)comboBox.ItemsSource;
            var picker = new PokemonPickerWindow(candidates, ResolvePokemon(comboBox), _mainWindow.Settings.GameTitle)
            {
                Owner = this
            };
            if (picker.ShowDialog() == true && picker.SelectedPokemon is PokemonEntry entry)
            {
                comboBox.SelectedItem = entry;
                comboBox.Text = entry.Name;
                UpdateSprite(comboBox);
            }
        }

        private void EditBoxNamesButton_Click(object sender, RoutedEventArgs e)
        {
            var editor = new BoxNameEditorWindow(EggSettings.BoxNames)
            {
                Owner = this
            };
            if (editor.ShowDialog() != true)
            {
                return;
            }

            // 選択は位置（ボックス何番目か）で引き継ぐ
            int[] selectedIndexes = BoxComboBoxes.Select(comboBox => comboBox.SelectedIndex).ToArray();
            EggSettings.BoxNames = editor.BoxNames;
            RefreshBoxLists(editor.BoxNames);
            int i = 0;
            foreach (ComboBox comboBox in BoxComboBoxes)
            {
                int index = selectedIndexes[i++];
                comboBox.SelectedIndex = index < editor.BoxNames.Count ? index : -1;
            }
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            ApplyToSettings();
            GameSettings settings = _mainWindow.Settings;
            string filePath = string.IsNullOrWhiteSpace(_mainWindow.ProjectFilePath)
                ? ProjectStore.CreateDefaultFilePath(string.IsNullOrWhiteSpace(settings.ProjectName) ? settings.GameTitle : settings.ProjectName)
                : _mainWindow.ProjectFilePath;
            try
            {
                ProjectStore.Save(settings, filePath);
                _mainWindow.ProjectFilePath = filePath;
                ProjectStore.AddRecentProject(filePath, settings);
                StatusText.Text = $"保存しました: {Path.GetFileName(filePath)}";
                AppLog.Write($"孵化の設定をプロジェクトに保存しました: {filePath}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"孵化の設定を保存できませんでした: {exception.Message}");
                MessageBox.Show(this, exception.Message, "保存エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void StartButton_Click(object sender, RoutedEventArgs e) => StartRun(remainingEggsOnly: false);

        /// <summary>町への移動やタマゴ作りをせず、手持ちとボックスに残っているタマゴから孵化を始める。</summary>
        private void ContinueButton_Click(object sender, RoutedEventArgs e) => StartRun(remainingEggsOnly: true);

        private void StartRun(bool remainingEggsOnly)
        {
            GameState firstStep = remainingEggsOnly ? GameState.PrepareHatching : GameState.FlyToTown;
            if (IsRunning)
            {
                return;
            }

            try
            {
                if (_isFieldRouteRunning())
                {
                    throw new InvalidOperationException("フィールドの色違い探しが操作中です。止めてから始めてください。");
                }

                if (_controllerAccessor() is not SwitchController controller)
                {
                    throw new InvalidOperationException("先にManualコントローラーを接続してください。");
                }

                // キャプチャボードは開き直さず、ゲーム画面で表示中の映像をそのまま使う。
                // 未接続のときだけ、ゲーム画面側で接続する。
                _mainWindow.EnsureCapturing();
                if (!_mainWindow.IsCapturing)
                {
                    throw new InvalidOperationException("映像がありません。ゲーム操作画面の「接続」でキャプチャボードに接続してください。");
                }

                Keyboard.ClearFocus();
                ApplyToSettings();
                EggSettings.Normalize();
                TemplateVisionAnalyzer? analyzer = TemplateVisionAnalyzer.TryLoadDefault(out string? error);
                if (analyzer is null)
                {
                    AppLog.Write($"画面判定テンプレートを読み込めませんでした（{error}）。画面の判定が要る工程は止まります。");
                }

                // 「孵化ステップ実行」と同じ工程を、町へ移動するところから確認なしで続けて動かす。
                // ルート・料理・町などの設定は「孵化ステップ実行」で入れたもの（プロジェクトの設定）を使う。
                var runner = new HatchStepRunner(
                    controller,
                    _mainWindow.TryCopyLatestFrame,
                    analyzer,
                    WindowsOcrLabelReader.Shared,
                    _mainWindow.Settings,
                    _mainWindow.ControllerProfile,
                    message => AppLog.Write($"[AUTO] {message}"));
                var cancellation = new CancellationTokenSource();
                _runCancellation = cancellation;
                _runner = runner;
                runner.FinishWhenEggsRunOut = remainingEggsOnly;
                _currentStep = firstStep;
                MessageText.Text = string.Empty;
                CurrentCountTextBox.Text = "0";
                _statusTimer.Start();
                UpdateStatus();
                AppLog.Write(remainingEggsOnly ? "自動孵化を、残りのタマゴから始めました。" : "自動孵化を開始しました。");

                HatchVideoDirector? video = EggSettings.RecordVideo ? CreateVideoDirector() : null;
                runner.ShinyKeptCallback = video is null ? null : video.OnShinyKept;
                StopKeepAwake();
                StartProgressReports(runner);
                HatchStatusReporter.Write(new HatchStatus("running", remainingEggsOnly ? "自動孵化を、残りのタマゴから始めました。" : "自動孵化を始めました。", "", HatchStepRunner.DisplayName(firstStep), "", 0, 0, null, DateTime.Now));
                Task.Run(() =>
                {
                    Exception? failure = null;
                    try
                    {
                        NavigationRunner.RunWithAutomaticMode(controller, () =>
                            runner.RunAll(firstStep, cancellation.Token, step =>
                                {
                                    _currentStep = step;
                                    video?.OnStep(step);
                                },
                                reason => HatchStatusReporter.Write(new HatchStatus("retrying", reason, "retry", HatchStepRunner.DisplayName(_currentStep), "", runner.HatchedTotal, runner.Restarts, null, DateTime.Now))));
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                    }

                    // 動画を閉じるのは裏で行い、止まった知らせを待たせない。
                    _ = video?.Finish(failure switch
                    {
                        null => HatchVideoEnd.Completed,
                        ShinyFoundException => HatchVideoEnd.Shiny,
                        _ => HatchVideoEnd.Stopped
                    });

                    // 止まった時と終わった時の画面を残す（End で止めた時は残さない）。
                    (string Screen, string? ImagePath) report = failure is OperationCanceledException
                        ? (string.Empty, null)
                        : runner.CaptureForReport(HatchStatusReporter.ImageFolder);
                    return (failure, report);
                }).ContinueWith(task =>
                {
                    analyzer?.Dispose();
                    (Exception? failure, (string Screen, string? ImagePath) report) = task.Result;
                    string step = HatchStepRunner.DisplayName(_currentStep);
                    string message = failure switch
                    {
                        null when runner.ShinyKept > 0 =>
                            $"タマゴが無くなったので終わりました（{runner.HatchedTotal} 匹孵しました）。残した色違い候補: {string.Join("、", runner.KeptShinyPlaces)}",
                        null => $"タマゴが無くなったので終わりました（{runner.HatchedTotal} 匹孵しました）。",
                        OperationCanceledException => $"停止しました（{runner.HatchedTotal} 匹孵しました）。",
                        ShinyFoundException => $"色違い候補で止めました: {failure.Message}",
                        HatchStepException or NavigationException => $"「{step}」で止まりました: {failure.Message}",
                        _ => $"「{step}」でエラーになりました: {failure.Message}"
                    };
                    string kind = failure switch
                    {
                        null => "",
                        OperationCanceledException => "end",
                        ShinyFoundException => "shiny",
                        HatchStepException => "stop",
                        _ => "error"
                    };
                    string state = failure switch
                    {
                        null => "completed",
                        OperationCanceledException => "ended",
                        _ => "stopped"
                    };
                    HatchStatusReporter.Write(new HatchStatus(state, message, kind, step, report.Screen, runner.HatchedTotal, runner.Restarts, report.ImagePath, DateTime.Now));
                    AppLog.Write($"自動孵化: {message}");
                    _statusTimer.Stop();
                    StopProgressReports();
                    CurrentCountTextBox.Text = runner.HatchedTotal.ToString();
                    MessageText.Text = message;
                    if (ReferenceEquals(_runCancellation, cancellation))
                    {
                        _runCancellation = null;
                    }

                    cancellation.Dispose();
                    if (state == "stopped")
                    {
                        // 止まったまま放っておかれても Switch がスリープしないよう、画面を変えない入力を時々送る。
                        StartKeepAwake(controller);
                    }

                    UpdateStatus();
                }, TaskScheduler.FromCurrentSynchronizationContext());
            }
            catch (Exception exception)
            {
                _runCancellation = null;
                _runner = null;
                StatusText.Text = $"開始エラー: {exception.Message}";
                AppLog.Write($"自動孵化開始エラー: {exception.Message}");
            }
        }

        /// <summary>自動孵化の動画が録れていない時に、すぐ画面で知らせる（孵化は続ける）。</summary>
        private void OnRecordingFailed(VideoRecorder recorder, string reason) => Dispatcher.BeginInvoke(() =>
        {
            if (IsRunning && Path.GetFileName(Path.GetDirectoryName(recorder.FilePath))!.StartsWith("孵化_", StringComparison.Ordinal))
            {
                MessageText.Text = $"動画を録れていません（孵化は続けます）: {reason}";
            }
        });

        /// <summary>この実行の動画を、Capture 先の video\孵化_日時 フォルダーに録画する。</summary>
        private HatchVideoDirector CreateVideoDirector()
        {
            string folder = Path.Combine(_mainWindow.VideoDirectory, $"孵化_{DateTime.Now:yyyyMMdd_HHmmss}");
            AppLog.Write($"自動孵化の動画を残します: {folder}");
            return new HatchVideoDirector(
                folder,
                _mainWindow.StartVideo,
                message => AppLog.Write($"[動画] {message}"));
        }

        private void EndButton_Click(object sender, RoutedEventArgs e)
        {
            StopAutomation();
        }

        /// <summary>実行中の工程を止める（ボタン操作の合間で止まり、押しっぱなしの入力は離す）。</summary>
        public void StopAutomation()
        {
            StopKeepAwake();
            try
            {
                _runCancellation?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            UpdateStatus();
        }

        private DispatcherTimer? _progressTimer;

        /// <summary>実行中は 1 時間ごとに経過を書き出す（Discord へ送るかは通知の設定の「1 時間ごとの経過」で決まる）。</summary>
        private void StartProgressReports(HatchStepRunner runner)
        {
            StopProgressReports();
            _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
            _progressTimer.Tick += (_, _) => HatchStatusReporter.Write(new HatchStatus(
                "progress", "自動孵化を続けています。", "", HatchStepRunner.DisplayName(_currentStep), "", runner.HatchedTotal, runner.Restarts, null, DateTime.Now));
            _progressTimer.Start();
        }

        private void StopProgressReports()
        {
            _progressTimer?.Stop();
            _progressTimer = null;
        }

        /// <summary>止まった後、Switch がスリープしないように入力を送る間隔。</summary>
        private static readonly TimeSpan KeepAwakeInterval = TimeSpan.FromMinutes(5);

        private DispatcherTimer? _keepAwakeTimer;

        /// <summary>
        /// 止まった後、5 分ごとに左スティックを右 50ms・左 50ms 倒す（tools\KeepSwitchAwake と同じ入力）。
        /// ボックスではカーソルが右へ動いて元に戻り、フィールドでは少し動いて戻るので、止まった時の画面は変わらない。
        /// Start・End・Manual・画面を閉じた時にやめる。
        /// </summary>
        private void StartKeepAwake(SwitchController controller)
        {
            StopKeepAwake();
            _keepAwakeTimer = new DispatcherTimer { Interval = KeepAwakeInterval };
            _keepAwakeTimer.Tick += (_, _) =>
            {
                if (IsRunning || _controllerAccessor() is not SwitchController current || !ReferenceEquals(current, controller))
                {
                    StopKeepAwake();
                    return;
                }

                Task.Run(() =>
                {
                    try
                    {
                        NavigationRunner.RunWithAutomaticMode(controller, () =>
                        {
                            controller.SendAutomaticReport(0, leftX: 0xFF);
                            Thread.Sleep(50);
                            controller.ReleaseAutomaticInputs();
                            Thread.Sleep(100);
                            controller.SendAutomaticReport(0, leftX: 0x00);
                            Thread.Sleep(50);
                            controller.ReleaseAutomaticInputs();
                        });
                        AppLog.Write("自動孵化が止まっているので、Switch がスリープしないよう左スティックを右・左に少し倒しました。");
                    }
                    catch (Exception exception)
                    {
                        AppLog.Write($"スリープ防止の入力を送れませんでした: {exception.Message}");
                    }
                });
            };
            _keepAwakeTimer.Start();
            AppLog.Write($"自動孵化が止まったので、{KeepAwakeInterval.TotalMinutes:0} 分ごとにスリープ防止の入力を送ります（Start・End・Manual でやめます）。");
        }

        private void StopKeepAwake()
        {
            if (_keepAwakeTimer is null)
            {
                return;
            }

            _keepAwakeTimer.Stop();
            _keepAwakeTimer = null;
            AppLog.Write("スリープ防止の入力をやめました。");
        }

        private void UpdateStatus()
        {
            if (_runCancellation is null)
            {
                StatusText.Text = "停止中";
                return;
            }

            StatusText.Text = _runCancellation.IsCancellationRequested
                ? "止めています…"
                : $"実行中: {HatchStepRunner.DisplayName(_currentStep)}";
            if (_runner is not null)
            {
                CurrentCountTextBox.Text = _runner.HatchedTotal.ToString();
            }
        }
    }
}