using System.IO;
using System.Windows;
using System.Windows.Controls;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using AutoGameApprication.Navigation;
using AutoGameApprication.Projects;
using Window = System.Windows.Window;

namespace AutoGameApprication
{
    /// <summary>
    /// Debug ビルド専用。マップを 1 回ずつ（8 方向）動かして、そらをとぶ・ポケセンの地点を手で地図に登録する。
    /// 左上の端で「座標をリセット」して (0, 0) にし、1 回動かすたびに画面が止まるのを待ってから座標を更新する
    /// （通常の上下左右 1 回 = 1 マス）。リセット後の操作は、登録した地点の道順として覚え、そらをとぶでは次からその道順で向かう。
    /// </summary>
    public partial class MapBuildDebugWindow : Window
    {
        private readonly MainWindow _mainWindow;
        private readonly Func<SwitchController?> _controllerAccessor;
        private readonly Func<bool> _isAutomationRunning;
        private NavigationRunner? _runner;
        private MapNavigator? _navigator;
        private SwitchController? _controller;
        private CancellationTokenSource? _cancellation;
        private IVisionAnalyzer? _analyzer;
        private bool _analyzerLoaded;

        public MapBuildDebugWindow(MainWindow mainWindow, Func<SwitchController?> controllerAccessor, Func<bool> isAutomationRunning)
        {
            _mainWindow = mainWindow;
            _controllerAccessor = controllerAccessor;
            _isAutomationRunning = isAutomationRunning;
            InitializeComponent();
            RefreshPlaces();
            Closed += (_, _) =>
            {
                _cancellation?.Cancel();
                _navigator?.ManualEnd();
            };
        }

        private NavigationSettings Settings => _mainWindow.Settings.Navigation ??= new NavigationSettings();

        private bool IsRunning => _cancellation is not null;

        /// <summary>地図（無ければ、手で登録するための空の地図を作る。原点は左上の端でのカーソルの位置 = (0, 0)）。</summary>
        private MapAtlas EnsureAtlas()
        {
            if (Settings.Atlas is null)
            {
                Settings.Atlas = new MapAtlas
                {
                    ZoomSequence = MapNavigationOptions.FormatButtonSequence(Settings.Map.ZoomSequence),
                    CornerViewX = -Settings.Map.CursorX,
                    CornerViewY = -Settings.Map.CursorY
                };
                AddLog("地図がまだ無いので、手で登録する用の空の地図を作りました（左上の端でのカーソルの位置が (0, 0)）。");
            }

            return Settings.Atlas;
        }

        /// <summary>初めての操作のときに、コントローラーと映像を確かめて手動の操作を始める（マップは自分で開いておく）。</summary>
        private bool EnsureNavigator()
        {
            // COM を閉じて開き直すとコントローラーが新しくなるので、毎回今のものを取り直す。
            if (_controllerAccessor() is not SwitchController controller)
            {
                AddLog("コントローラーが未接続です。ゲーム操作画面の「Manual」で接続してください。");
                return false;
            }

            if (_navigator is not null && _runner is not null)
            {
                if (!ReferenceEquals(controller, _controller))
                {
                    _runner.UseController(controller);
                    _controller = controller;
                    AddLog("コントローラーが接続し直されたので、新しい接続で動かします（座標はそのままです）。");
                }

                return true;
            }

            if (!_mainWindow.IsCapturing)
            {
                AddLog("映像がありません。ゲーム操作画面の「接続」でキャプチャボードに接続してください。");
                return false;
            }

            if (_isAutomationRunning())
            {
                AddLog("AUTO の実行中です。止めてから使ってください。");
                return false;
            }

            EnsureAnalyzer();
            _controller = controller;
            _runner = new NavigationRunner(
                controller,
                _mainWindow.TryCopyLatestFrame,
                _analyzer,
                Settings,
                _mainWindow.ControllerProfile,
                message => Dispatcher.BeginInvoke(() => AddLog(message)));
            _navigator = _runner.CreateNavigatorForDebug();
            return true;
        }

        private void ResetButton_Click(object sender, RoutedEventArgs e)
        {
            MapAtlas atlas = EnsureAtlas();
            Run(null, token => _navigator!.ManualReset(atlas, token));
        }

        private void ArrowButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string tag } || tag.Split(',') is not [string xText, string yText])
            {
                return;
            }

            if (!int.TryParse(StepMillisecondsTextBox.Text, out int unitMilliseconds) || unitMilliseconds is < 1 or > 3000)
            {
                AddLog("通常の時間は 1〜3000ms で入れてください。");
                return;
            }

            int milliseconds = unitMilliseconds;
            if (LongStepRadio.IsChecked == true &&
                (!int.TryParse(LongStepMillisecondsTextBox.Text, out milliseconds) || milliseconds is < 1 or > 3000))
            {
                AddLog("長めの時間は 1〜3000ms で入れてください。");
                return;
            }

            int dx = int.Parse(xText);
            int dy = int.Parse(yText);
            MapAtlas atlas = EnsureAtlas();
            Run(null, token => _navigator!.ManualStep(atlas, dx, dy, milliseconds, unitMilliseconds, token));
        }

        private void SnapButton_Click(object sender, RoutedEventArgs e)
        {
            MapAtlas atlas = EnsureAtlas();
            Run("アイコンに合わせる", token => _navigator!.ManualSnap(atlas, token));
        }

        private void ReadNameButton_Click(object sender, RoutedEventArgs e) =>
            Run("札を読む", token =>
            {
                string? name = _navigator!.ManualReadName(token);
                if (name is not null)
                {
                    Dispatcher.Invoke(() => NameTextBox.Text = name);
                }
            });

        private void RegisterButton_Click(object sender, RoutedEventArgs e)
        {
            if (_navigator is null)
            {
                AddLog("先にマップを開いて「座標をリセット」を押してください。");
                return;
            }

            string name = NameTextBox.Text.Trim();
            if (name.Length == 0)
            {
                AddLog("名前を入れてください（「札を読む」で入ります）。");
                return;
            }

            _navigator.ManualRegister(EnsureAtlas(), name);
            RefreshPlaces();
            UpdatePosition();
        }

        private void GoButton_Click(object sender, RoutedEventArgs e)
        {
            if (PlaceList.SelectedItem is not MapIcon { Name: string name } icon)
            {
                AddLog("一覧から地点を選んでください。");
                return;
            }

            MapAtlas atlas = EnsureAtlas();
            Run($"「{name}」へ移動", token =>
            {
                // 道順で向かう処理は自分で画面を取り直すので、手動の画面はいったん手放す。
                _navigator!.ManualEnd();
                _navigator.AlignByAtlasName(atlas, name, token);
                _navigator.ManualContinueAt(icon, token);
            });
        }

        private void RemoveButton_Click(object sender, RoutedEventArgs e)
        {
            if (PlaceList.SelectedItem is MapIcon icon)
            {
                AddLog($"名前を外しました: {icon}");
                icon.Name = null;
                icon.RouteFromOrigin = null;
                RefreshPlaces();
            }
        }

        private void SurveyButton_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(SurveyWidthTextBox.Text, out int width) || width is < 1 or > 500 ||
                !int.TryParse(SurveyHeightTextBox.Text, out int height) || height is < 1 or > 500 ||
                !int.TryParse(SurveyRowTextBox.Text, out int rowSpacing) || rowSpacing is < 1 or > 50)
            {
                AddLog("横・縦・行の間隔を数字で入れてください。");
                return;
            }

            if (!int.TryParse(StepMillisecondsTextBox.Text, out int unitMilliseconds) || unitMilliseconds is < 1 or > 3000 ||
                !int.TryParse(LongStepMillisecondsTextBox.Text, out int longMilliseconds) || longMilliseconds is < 1 or > 3000)
            {
                AddLog("通常・長めの時間は 1〜3000ms で入れてください。");
                return;
            }

            // 画面の部品は別のスレッドから触れないので、先に値を取り出しておく。
            bool readEveryCell = ReadEveryCellCheckBox.IsChecked == true;
            MapAtlas atlas = EnsureAtlas();
            Run("端から端まで自動で登録", token => _navigator!.ManualSurvey(
                atlas,
                width,
                height,
                rowSpacing,
                readEveryCell,
                unitMilliseconds,
                longMilliseconds,
                () => Dispatcher.BeginInvoke(() =>
                {
                    RefreshPlaces();
                    UpdatePosition();
                }),
                token));
        }

        private void UndoButton_Click(object sender, RoutedEventArgs e)
        {
            if (IsRunning || _navigator is null)
            {
                return;
            }

            _navigator.ManualUndo();
            UpdatePosition();
        }

        private void StopButton_Click(object sender, RoutedEventArgs e) => _cancellation?.Cancel();

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            GameSettings settings = _mainWindow.Settings;
            string filePath = string.IsNullOrWhiteSpace(_mainWindow.ProjectFilePath)
                ? ProjectStore.CreateDefaultFilePath(string.IsNullOrWhiteSpace(settings.ProjectName) ? settings.GameTitle : settings.ProjectName)
                : _mainWindow.ProjectFilePath;
            try
            {
                ProjectStore.Save(settings, filePath);
                _mainWindow.ProjectFilePath = filePath;
                ProjectStore.AddRecentProject(filePath, settings);
                AddLog($"プロジェクトに保存しました: {Path.GetFileName(filePath)}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AddLog($"保存できませんでした: {exception.Message}");
            }
        }

        /// <summary>操作を 1 つ別のスレッドで行う（コントローラーは自動操作にしてから送る）。title が null ならログに始まり・終わりを出さない。</summary>
        private void Run(string? title, Action<CancellationToken> action)
        {
            if (IsRunning)
            {
                AddLog("前の操作が終わるまで待ってください。");
                return;
            }

            if (!EnsureNavigator())
            {
                return;
            }

            SwitchController controller = _controller!;
            if (int.TryParse(GapMillisecondsTextBox.Text, out int gap) && gap is >= 0 and <= 3000)
            {
                _navigator!.ManualGapMilliseconds = gap;
            }

            var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            StopButton.IsEnabled = true;
            if (title is not null)
            {
                AddLog($"{title} …");
            }

            Task.Run(() => NavigationRunner.RunWithAutomaticMode(controller, () => action(cancellation.Token)))
                .ContinueWith(task =>
                {
                    _cancellation = null;
                    cancellation.Dispose();
                    if (!IsLoaded)
                    {
                        return;
                    }

                    StopButton.IsEnabled = false;
                    switch (task.Exception?.GetBaseException())
                    {
                        case null:
                            break;
                        case OperationCanceledException:
                            AddLog("停止しました。");
                            break;
                        case Exception error:
                            AddLog($"止めました: {error.Message}");
                            break;
                    }

                    UpdatePosition();
                    RefreshPlaces();
                }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void UpdatePosition()
        {
            if (_navigator is null)
            {
                return;
            }

            var grid = _navigator.ManualGrid;
            PositionText.Text = _navigator.ManualOriginKnown
                ? $"座標: ({grid.X:0.#}, {grid.Y:0.#})  (0, 0) からの操作 {_navigator.ManualSteps.Count} 回"
                : "座標: まだリセットしていません";
        }

        private void RefreshPlaces()
        {
            object? selected = PlaceList.SelectedItem;
            PlaceList.ItemsSource = Settings.Atlas?.Icons
                .Where(icon => !string.IsNullOrWhiteSpace(icon.Name))
                .OrderBy(icon => icon.Name, StringComparer.Ordinal)
                .ToList();
            PlaceList.SelectedItem = selected;
        }

        private void EnsureAnalyzer()
        {
            if (_analyzerLoaded)
            {
                return;
            }

            _analyzerLoaded = true;
            _analyzer = TemplateVisionAnalyzer.TryLoadDefault(out string? error);
            if (_analyzer is null)
            {
                AddLog($"画面判定テンプレートを読み込めませんでした（{error}）。画面の確認をせずに動きます。");
            }
        }

        private void AddLog(string message)
        {
            LogTextBox.AppendText($"{DateTime.Now:HH:mm:ss} {message}{Environment.NewLine}");
            LogTextBox.ScrollToEnd();
        }
    }
}
