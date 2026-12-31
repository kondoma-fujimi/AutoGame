using System.Globalization;
using System.IO;
using Microsoft.Win32;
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

        // 「プロジェクトの地図を開く」で開いたファイル（保存はここに地図だけ書き戻す）。null なら今のプロジェクト。
        private string? _mapFilePath;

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
                AddLog("コントローラーが未接続です。ゲーム操作画面の「Pad」で接続してください。");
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
                AddLog("映像がありません。ゲーム操作画面の「Capture board」でキャプチャボードに接続してください。");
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
            Run(null, token =>
            {
                // 座標は縮尺ごとに違うので、リセットの前に縮尺をそろえる（マップでなければ開く）。
                _runner!.EnsureMapOpen(token);
                _navigator!.ManualRefreshFrame(token);
                _navigator.ManualReset(atlas, token);
            });
        }

        private void ZoomButton_Click(object sender, RoutedEventArgs e)
        {
            Run("マップの縮尺をそろえる", token =>
            {
                _runner!.EnsureMapOpen(token);
                _navigator!.ManualRefreshFrame(token);
            });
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
            Run($"「{name}」へ移動（左上から）", token =>
            {
                _runner!.EnsureMapOpen(token);
                // 道順で向かう処理は自分で画面を取り直すので、手動の画面はいったん手放す。
                _navigator!.ManualEnd();
                _navigator.AlignByAtlasName(atlas, name, token);
                _navigator.ManualContinueAt(icon, token);
            });
        }

        private void GoFromHereButton_Click(object sender, RoutedEventArgs e)
        {
            PlaceList.CommitEdit(DataGridEditingUnit.Row, true);
            if (PlaceList.SelectedItem is not MapIcon { Name: string name })
            {
                AddLog("一覧から地点を選んでください。");
                return;
            }

            MapAtlas atlas = EnsureAtlas();
            Run($"「{name}」へ移動（現在地から）", token =>
            {
                _runner!.EnsureMapOpen(token);
                _navigator!.AlignFromHere(atlas, name, token);
            });
        }

        private int UnitMilliseconds => int.TryParse(StepMillisecondsTextBox.Text, out int value) && value is >= 1 and <= 3000 ? value : 50;

        private void OpenMapFileButton_Click(object sender, RoutedEventArgs e)
        {
            if (IsRunning)
            {
                AddLog("操作が終わるまで待ってください。");
                return;
            }

            var dialog = new OpenFileDialog
            {
                Title = "地図を直すプロジェクトを開く",
                Filter = ProjectStore.OpenFileFilter,
                CheckFileExists = true,
                InitialDirectory = ProjectStore.DialogInitialDirectory
            };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                GameSettings file = ProjectStore.Load(dialog.FileName);
                if (file.Navigation?.Atlas is not MapAtlas atlas)
                {
                    AddLog($"{Path.GetFileName(dialog.FileName)} には地図がありません。");
                    return;
                }

                // この画面と移動の画面は、開いた地図をそのまま使う（直したものがすぐ試せる）。
                Settings.Atlas = atlas;
                _mapFilePath = dialog.FileName;
                MapFileText.Text = $"開いている地図: {Path.GetFileName(dialog.FileName)}";
                RefreshPlaces();
                AddLog($"{Path.GetFileName(dialog.FileName)} の地図を開きました（名前のある地点 {atlas.NamedCount} 個）。一覧の名前・X・Y はそのまま書き換えられます。「プロジェクトに保存」でこのファイルに書き戻します。");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
            {
                AddLog($"開けませんでした: {exception.Message}");
            }
        }

        /// <summary>一覧で書き換えた地点の道順を、新しい座標に合わせて作り直す。</summary>
        /// <summary>一覧はふだん書き換えられない。選んだ行だけ、このボタンで書き換えられるようにする。</summary>
        private void EditPlaceButton_Click(object sender, RoutedEventArgs e)
        {
            if (PlaceList.SelectedItem is not MapIcon icon)
            {
                AddLog("編集する行を一覧から選んでください。");
                return;
            }

            PlaceList.IsReadOnly = false;
            PlaceList.CurrentCell = new DataGridCellInfo(icon, PlaceList.Columns[0]);
            PlaceList.Focus();
            PlaceList.BeginEdit();
            AddLog($"「{icon.Name}」を編集できます。Enter で確定、Esc で取り消します。");
        }

        private void PlaceList_RowEditEnding(object? sender, DataGridRowEditEndingEventArgs e)
        {
            // 確定・取り消しのどちらでも、終わったら書き換えられない状態に戻す。
            Dispatcher.BeginInvoke(() => PlaceList.IsReadOnly = true);
            if (e.EditAction != DataGridEditAction.Commit || e.Row.Item is not MapIcon icon)
            {
                return;
            }

            // 書き換えが MapIcon に入ってから直す。
            Dispatcher.BeginInvoke(() =>
            {
                ApplyGrid(icon);
                AddLog($"直しました: {icon}");
            });
        }

        /// <summary>座標（マス）に合わせて、道順と地図の画素の位置をそろえる。</summary>
        private void ApplyGrid(MapIcon icon)
        {
            if (icon.GridX is not double gx || icon.GridY is not double gy)
            {
                return;
            }

            icon.RouteFromOrigin = MapNavigator.GridRoute(new OpenCvSharp.Point2d(gx, gy), UnitMilliseconds);
            if (Settings.Atlas is { GridPixelsX: double px, GridPixelsY: double py } atlas)
            {
                icon.X = Math.Round(gx * px, 1);
                icon.Y = Math.Round(gy * py, 1);
                icon.Block = atlas.BlockOf(icon.X, icon.Y);
            }
        }

        private void AddPlaceButton_Click(object sender, RoutedEventArgs e)
        {
            string name = AddNameTextBox.Text.Trim();
            if (name.Length == 0 ||
                !double.TryParse(AddXTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
                !double.TryParse(AddYTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
            {
                AddLog("名前と X・Y（マス。小数は 12.5 のように）を入れてください。");
                return;
            }

            MapAtlas atlas = EnsureAtlas();
            if (atlas.FindNamed(name) is MapIcon existing)
            {
                existing.GridX = x;
                existing.GridY = y;
                ApplyGrid(existing);
                AddLog($"同じ名前があったので座標を直しました: {existing}");
            }
            else
            {
                var icon = new MapIcon
                {
                    Id = atlas.Icons.Count == 0 ? 1 : atlas.Icons.Max(other => other.Id) + 1,
                    Kind = "manual",
                    Seen = 1,
                    Name = name,
                    GridX = x,
                    GridY = y
                };
                ApplyGrid(icon);
                atlas.Icons.Add(icon);
                AddLog($"追加しました: {icon}");
            }

            AddNameTextBox.Text = string.Empty;
            RefreshPlaces();
        }

        private void SetToCurrentButton_Click(object sender, RoutedEventArgs e)
        {
            if (PlaceList.SelectedItem is not MapIcon icon)
            {
                AddLog("一覧から地点を選んでください。");
                return;
            }

            if (_navigator is not { ManualOriginKnown: true })
            {
                AddLog("今の座標が分かりません。先に「座標をリセット」してから動かしてください。");
                return;
            }

            icon.GridX = _navigator.ManualGrid.X;
            icon.GridY = _navigator.ManualGrid.Y;
            ApplyGrid(icon);
            AddLog($"今の座標に直しました: {icon}");
            RefreshPlaces();
        }

        private void DeletePlaceButton_Click(object sender, RoutedEventArgs e)
        {
            if (PlaceList.SelectedItem is MapIcon icon && Settings.Atlas is MapAtlas atlas)
            {
                atlas.Icons.Remove(icon);
                AddLog($"消しました: {icon}");
                RefreshPlaces();
            }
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
            Run("端から端まで自動で登録", token =>
            {
                _runner!.EnsureMapOpen(token);
                _navigator!.ManualRefreshFrame(token);
                _navigator.ManualSurvey(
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
                token);
            });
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
            PlaceList.CommitEdit(DataGridEditingUnit.Row, true);
            if (_mapFilePath is not null)
            {
                // 開いたファイルには地図だけを書き戻す（ほかの設定はそのファイルのまま）。
                try
                {
                    GameSettings file = ProjectStore.Load(_mapFilePath);
                    (file.Navigation ??= new NavigationSettings()).Atlas = Settings.Atlas;
                    ProjectStore.Save(file, _mapFilePath);
                    AddLog($"地図を {Path.GetFileName(_mapFilePath)} に保存しました。");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
                {
                    AddLog($"保存できませんでした: {exception.Message}");
                }

                return;
            }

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

            _navigator!.FastMoves = FastMoveCheckBox.IsChecked == true;

            var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            StopButton.IsEnabled = true;
            // 動かしている間も、今の座標と最後に読んだ札を画面に出し続ける。
            var live = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            live.Tick += (_, _) =>
            {
                if (!ReferenceEquals(_cancellation, cancellation))
                {
                    live.Stop();
                }

                UpdatePosition();
            };
            live.Start();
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
            string label = _navigator.LastReadLabel is string read ? $"  最後に読んだ札「{read}」" : "";
            PositionText.Text = _navigator.ManualOriginKnown
                ? $"座標: ({grid.X:0.#}, {grid.Y:0.#}){label}"
                : $"座標: まだ分かりません{label}";
        }

        private void RefreshPlaces()
        {
            // 書き換え中の行があると一覧を入れ替えられないので、先に確定する。
            PlaceList.CommitEdit(DataGridEditingUnit.Row, true);
            object? selected = PlaceList.SelectedItem;
            IEnumerable<MapIcon> places = Settings.Atlas?.Icons
                .Where(icon => !string.IsNullOrWhiteSpace(icon.Name) || icon.GridX is not null) ?? Enumerable.Empty<MapIcon>();
            // 座標の無い地点は X・Y の並びでは最後にする。
            places = (SortComboBox?.SelectedIndex ?? 0) switch
            {
                1 => places.OrderBy(icon => icon.GridX ?? double.MaxValue).ThenBy(icon => icon.GridY ?? double.MaxValue).ThenBy(icon => icon.Name, StringComparer.Ordinal),
                2 => places.OrderBy(icon => icon.GridY ?? double.MaxValue).ThenBy(icon => icon.GridX ?? double.MaxValue).ThenBy(icon => icon.Name, StringComparer.Ordinal),
                _ => places.OrderBy(icon => icon.Name, StringComparer.Ordinal),
            };
            PlaceList.ItemsSource = places.ToList();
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

        /// <summary>登録した地点名の読み違いを、地点一覧（SVそらをとぶ地点一覧.md）の名前に直す。</summary>
        private void FixNamesButton_Click(object sender, RoutedEventArgs e)
        {
            PlaceList.CommitEdit(DataGridEditingUnit.Row, true);
            if (Settings.Atlas is not MapAtlas atlas)
            {
                AddLog("地図がありません。");
                return;
            }

            IReadOnlyList<string> listNames = MapNames.DefaultListNames;
            if (listNames.Count == 0)
            {
                AddLog("地点一覧（SVそらをとぶ地点一覧.md）が見つかりません。");
                return;
            }

            int changed = 0;
            var unknown = new List<string>();
            foreach (MapIcon icon in atlas.Icons.Where(icon => !string.IsNullOrWhiteSpace(icon.Name)))
            {
                string name = icon.Name!;
                if (MapNames.Best(name, listNames) is not string fixedName)
                {
                    unknown.Add(name);
                    continue;
                }

                // 一覧表は「テーブルシティ 西門」のように空白で区切っていることがあるので、札と同じ「:」にする。
                fixedName = fixedName.Replace('：', ':').Replace(' ', ':').Replace("::", ":");
                static string Plain(string text) => new(MapReference.NormalizeLabel(text).Where(c => c is not (':' or '・' or '.')).ToArray());
                if (Plain(fixedName) == Plain(name))
                {
                    continue;
                }

                if (atlas.Icons.Any(other => other != icon && other.Name is string otherName && MapReference.NormalizeLabel(otherName) == MapReference.NormalizeLabel(fixedName)))
                {
                    AddLog($"「{name}」→「{fixedName}」は、同じ名前の地点がもうあるので直しませんでした（どちらかが違う地点かもしれません）。");
                    continue;
                }

                AddLog($"「{name}」→「{fixedName}」");
                icon.Name = fixedName;
                changed++;
            }

            AddLog($"{changed} か所の名前を直しました。" +
                   (unknown.Count > 0 ? $"一覧表に無い名前（そのまま）: {string.Join("、", unknown)}。" : "") +
                   (changed > 0 ? "「プロジェクトに保存」で保存してください。" : ""));
            RefreshPlaces();
        }

        /// <summary>地図全体を回って、未登録のそらをとぶ地点を探して足す。終わったら、まだ地図に無い地点一覧の名前もログに出す。</summary>
        private void FindNewButton_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(SurveyWidthTextBox.Text, out int width) || width is < 1 or > 500 ||
                !int.TryParse(SurveyHeightTextBox.Text, out int height) || height is < 1 or > 500)
            {
                AddLog("横・縦を数字で入れてください。");
                return;
            }

            if (!int.TryParse(StepMillisecondsTextBox.Text, out int unitMilliseconds) || unitMilliseconds is < 1 or > 3000 ||
                !int.TryParse(LongStepMillisecondsTextBox.Text, out int longMilliseconds) || longMilliseconds is < 1 or > 3000)
            {
                AddLog("通常・長めの時間は 1〜3000ms で入れてください。");
                return;
            }

            MapAtlas atlas = EnsureAtlas();
            Run("未登録の地点を探して登録", token =>
            {
                _runner!.EnsureMapOpen(token);
                _navigator!.ManualRefreshFrame(token);
                try
                {
                    _navigator.ManualFindUnregistered(atlas, width, height, unitMilliseconds, longMilliseconds,
                        () => Dispatcher.BeginInvoke(() =>
                        {
                            RefreshPlaces();
                            UpdatePosition();
                        }),
                        token);
                }
                finally
                {
                    // 地点一覧にあって、まだ地図に無い名前（ゲームで開いていない祠・十景などもある）。
                    List<string> missing = MapReference.ParseFlyPointList(ReadFlyPointListLines())
                        .Where(point => MapNames.ListNames(point.Name).All(name => atlas.FindNamed(name) is null))
                        .Select(point => point.Name.Replace("※", "").Trim())
                        .ToList();
                    Dispatcher.BeginInvoke(() => AddLog(missing.Count == 0
                        ? "地点一覧の地点は全部地図にあります。"
                        : $"地点一覧にあって、まだ地図に無い地点 {missing.Count} か所: {string.Join("、", missing)}（「プロジェクトに保存」を忘れずに）"));
                }
            });
        }

        private static IEnumerable<string> ReadFlyPointListLines()
        {
            string path = Path.Combine(ScreenTemplateCatalog.DefaultDirectory, new MapReferenceDefinition().FlyPointList);
            if (!File.Exists(path))
            {
                return Array.Empty<string>();
            }

            // DLC（キタカミ・ブルーベリー学園）の表は地図が別なので除く。
            return File.ReadAllLines(path).TakeWhile(line => !line.StartsWith("## 別枠", StringComparison.Ordinal));
        }

        private void SortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (IsLoaded)
            {
                RefreshPlaces();
            }
        }

        /// <summary>
        /// 一覧に今並んでいる順番で、座標のある地点すべてへ現在地から移動して、合ったかを md ファイルにまとめる。
        /// </summary>
        private void TestAllButton_Click(object sender, RoutedEventArgs e)
        {
            PlaceList.CommitEdit(DataGridEditingUnit.Row, true);
            // 見出しで並べ替えていてもその順番になるよう、表示の並び（Items）から取る。
            List<(string Name, double X, double Y)> targets = PlaceList.Items.OfType<MapIcon>()
                .Where(icon => !string.IsNullOrWhiteSpace(icon.Name) && icon.GridX is not null && icon.GridY is not null)
                .Select(icon => (icon.Name!, icon.GridX!.Value, icon.GridY!.Value))
                .ToList();
            if (targets.Count == 0)
            {
                AddLog("座標のある地点が一覧にありません。");
                return;
            }

            MapAtlas atlas = EnsureAtlas();
            string source = _mapFilePath is not null ? Path.GetFileName(_mapFilePath) : "今のプロジェクト";
            // 今どこへ向かっているかと、かかっている時間を画面に出す。
            DateTime testStarted = DateTime.Now;
            DateTime pointStarted = testStarted;
            string current = "準備中";
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            void ShowStatus()
            {
                TestStatusText.Text = $"テスト中: {current}　この地点 {DateTime.Now - pointStarted:mm\\:ss}　全体 {DateTime.Now - testStarted:hh\\:mm\\:ss}";
            }

            timer.Tick += (_, _) =>
            {
                if (IsRunning)
                {
                    ShowStatus();
                }
                else
                {
                    timer.Stop();
                    TestStatusText.Text += "（終わりました）";
                }
            };
            TestStatusText.Visibility = Visibility.Visible;
            ShowStatus();
            timer.Start();
            Run($"一覧の全地点（{targets.Count} か所）へ順に移動", token =>
            {
                DateTime started = testStarted;
                var results = new List<(int No, string Name, double X, double Y, string Result, string? Label, string? End, string? Suggestion, double Seconds, string? Note)>();
                string WriteReport(bool finished)
                {
                    return WriteMoveTestReport(source, started, targets.Count, results, finished);
                }

                try
                {
                    _runner!.EnsureMapOpen(token);
                    for (int i = 0; i < targets.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        (string name, double x, double y) = targets[i];
                        string label = $"[{i + 1}/{targets.Count}] 「{name}」({x:0.#}, {y:0.#}) へ移動中";
                        Dispatcher.BeginInvoke(() =>
                        {
                            current = label;
                            pointStarted = DateTime.Now;
                            ShowStatus();
                            AddLog($"[{i + 1}/{targets.Count}] 「{name}」({x:0.#}, {y:0.#}) へ移動します。");
                        });
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        string result;
                        string? note = null;
                        try
                        {
                            result = _navigator!.AlignFromHere(atlas, name, token) ? "OK" : "NG";
                            note = _navigator.LastAlignFailure;
                        }
                        catch (OperationCanceledException)
                        {
                            // 止めた地点も、そこまでの様子を残す。
                            string? stopEnd = _navigator!.ManualOriginKnown ? $"({_navigator.ManualGrid.X:0.#}, {_navigator.ManualGrid.Y:0.#})" : null;
                            results.Add((i + 1, name, x, y, "停止", _navigator.LastAlignName, stopEnd, null, watch.Elapsed.TotalSeconds, "途中で停止した"));
                            throw;
                        }
                        catch (Exception error)
                        {
                            result = "エラー";
                            note = error.Message;
                        }

                        string? end = _navigator!.ManualOriginKnown ? $"({_navigator.ManualGrid.X:0.#}, {_navigator.ManualGrid.Y:0.#})" : null;
                        string? suggestion = _navigator.LastAlignSuggestion is { } fix ? $"({fix.X:0.#}, {fix.Y:0.#})" : null;
                        results.Add((i + 1, name, x, y, result, _navigator.LastAlignName, end, suggestion, watch.Elapsed.TotalSeconds, note));
                    }
                }
                finally
                {
                    string path = WriteReport(results.Count == targets.Count);
                    int ok = results.Count(r => r.Result == "OK");
                    Dispatcher.BeginInvoke(() => AddLog($"結果: {ok} / {results.Count} か所で合いました（全 {targets.Count} か所）。{path} に書き出しました。"));
                }
            });
        }

        private static string WriteMoveTestReport(
            string source,
            DateTime started,
            int total,
            IReadOnlyList<(int No, string Name, double X, double Y, string Result, string? Label, string? End, string? Suggestion, double Seconds, string? Note)> results,
            bool finished)
        {
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AutoGame", "Reports");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"map_move_test_{started:yyyyMMdd_HHmmss}.md");
            static string Cell(string? text) => (text ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
            int ok = results.Count(r => r.Result == "OK");
            var builder = new System.Text.StringBuilder();
            builder.AppendLine("# 地図の全地点への移動テスト");
            builder.AppendLine();
            builder.AppendLine($"- 地図: {source}");
            builder.AppendLine($"- 開始: {started:yyyy-MM-dd HH:mm:ss}");
            DateTime ended = DateTime.Now;
            builder.AppendLine($"- 終了: {ended:yyyy-MM-dd HH:mm:ss}{(finished ? "" : "（途中で止まりました）")}");
            builder.AppendLine($"- かかった時間: {ended - started:hh\\:mm\\:ss}（1 か所あたり平均 {(results.Count > 0 ? results.Average(r => r.Seconds) : 0):0.0} 秒、OK だけの平均 {(results.Any(r => r.Result == "OK") ? results.Where(r => r.Result == "OK").Average(r => r.Seconds) : 0):0.0} 秒）");
            builder.AppendLine($"- 結果: {ok} / {results.Count} か所で合いました（全 {total} か所）");
            builder.AppendLine();
            builder.AppendLine("終わった座標は、最後に読んだ札の地点の座標から数えた見込みです。座標の直し候補は、登録した座標から離れた所で目的地の札が出たときの、その所の座標（見込み）です。");
            builder.AppendLine();
            builder.AppendLine("| # | 地点 | X | Y | 結果 | 最後に読んだ札 | 終わった座標 | 座標の直し候補 | 秒 | 原因 |");
            builder.AppendLine("|---:|---|---:|---:|---|---|---|---|---:|---|");
            foreach (var r in results)
            {
                builder.AppendLine($"| {r.No} | {Cell(r.Name)} | {r.X:0.#} | {r.Y:0.#} | {r.Result} | {Cell(r.Label)} | {Cell(r.End)} | {Cell(r.Suggestion)} | {r.Seconds:0.0} | {Cell(r.Note)} |");
            }

            var failed = results.Where(r => r.Result != "OK").ToList();
            if (failed.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("## 合わなかった地点と原因");
                builder.AppendLine();
                foreach (var r in failed)
                {
                    builder.AppendLine($"- {r.Name}（{r.X:0.#}, {r.Y:0.#}）: {r.Note ?? "原因不明"}");
                }

                builder.AppendLine();
                builder.AppendLine("## 原因ごとの数");
                builder.AppendLine();
                foreach (var group in failed.GroupBy(r => r.Note ?? "原因不明").OrderByDescending(g => g.Count()))
                {
                    builder.AppendLine($"- {group.Key}: {group.Count()} か所");
                }
            }

            File.WriteAllText(path, builder.ToString(), new System.Text.UTF8Encoding(false));
            return path;
        }

        private void AddLog(string message)
        {
            LogTextBox.AppendText($"{DateTime.Now:HH:mm:ss} {message}{Environment.NewLine}");
            LogTextBox.ScrollToEnd();
        }
    }
}
