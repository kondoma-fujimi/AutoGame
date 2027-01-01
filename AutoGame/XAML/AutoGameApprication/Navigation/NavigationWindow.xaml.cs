using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using AutoGameApprication.FieldSearch;
using AutoGameApprication.Projects;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using Window = System.Windows.Window;

namespace AutoGameApprication.Navigation
{
    /// <summary>
    /// キャラクター移動の画面。マップの目的地の登録、ルートの記録、そらをとぶ・ルート再生の実行を行う。
    /// 登録した内容はプロジェクトの設定（GameSettings.Navigation）に入り、プロジェクトの保存で残る。
    /// </summary>
    public partial class NavigationWindow : Window
    {
        private const string NoRoute = "（なし）";
        private const string AnyTerastal = "どのタイプでも";
        private const int MaxLogLength = 60_000;

        private readonly MainWindow _mainWindow;
        private readonly Func<SwitchController?> _controllerAccessor;
        private readonly Func<bool> _isAutomationRunning;
        private readonly DispatcherTimer _recordingTimer;
        private TemplateVisionAnalyzer? _analyzer;
        private bool _analyzerLoaded;
        private RouteRecorder? _recorder;
        private string _recordingName = string.Empty;
        private CancellationTokenSource? _runCancellation;

        public NavigationWindow(MainWindow mainWindow, Func<SwitchController?> controllerAccessor, Func<bool> isAutomationRunning)
        {
            _mainWindow = mainWindow;
            _controllerAccessor = controllerAccessor;
            _isAutomationRunning = isAutomationRunning;
            InitializeComponent();

            _recordingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _recordingTimer.Tick += (_, _) => UpdateRecordingText();

            TerastalTypeComboBox.ItemsSource = MapTerastal.Types.Select(type => type.Name).Prepend(AnyTerastal).ToList();
            TerastalTypeComboBox.SelectedIndex = 0;
            // 並びは TravelStyle と同じ。
            TerastalStyleComboBox.ItemsSource = new[] { "滑空", "飛行（ZR）", "飛行（左押し込み）" };
            TerastalStyleComboBox.SelectedIndex = 0;
            LoadMapOptions();
            RefreshLists();
            UpdateAtlasText();
            Closed += NavigationWindow_Closed;
        }

        /// <summary>そらをとぶ・ルート再生を実行中か。</summary>
        public bool IsRunning => _runCancellation is not null;

        private NavigationSettings Settings => _mainWindow.Settings.Navigation ??= new NavigationSettings();

        // ------------------------------------------------------------------
        // 一覧の表示
        // ------------------------------------------------------------------

        private sealed class DestinationItem
        {
            public DestinationItem(MapDestination destination)
            {
                Destination = destination;
                Label = destination.ToString();
                if (destination.TemplatePng.Length > 0)
                {
                    using Mat image = NavigationImages.DecodeGrayPng(destination.TemplatePng);
                    if (!image.Empty())
                    {
                        Preview = image.ToBitmapSource();
                        Preview.Freeze();
                    }
                }
            }

            public MapDestination Destination { get; }
            public string Label { get; }
            public ImageSource? Preview { get; }
        }

        private void RefreshLists(string? selectDestination = null, string? selectRoute = null)
        {
            selectDestination ??= (DestinationList.SelectedItem as DestinationItem)?.Destination.Name;
            selectRoute ??= (RouteList.SelectedItem as MovementRoute)?.Name;

            var destinationItems = Settings.Destinations.Select(destination => new DestinationItem(destination)).ToList();
            DestinationList.ItemsSource = destinationItems;
            DestinationList.SelectedItem = destinationItems.FirstOrDefault(item => item.Destination.Name == selectDestination);

            RouteList.ItemsSource = Settings.Routes.ToList();
            RouteList.SelectedItem = Settings.Routes.FirstOrDefault(route => route.Name == selectRoute);

            string? afterRoute = (DestinationList.SelectedItem as DestinationItem)?.Destination.RouteAfterArrival;
            AfterRouteComboBox.ItemsSource = new[] { NoRoute }.Concat(Settings.Routes.Select(route => route.Name)).ToList();
            AfterRouteComboBox.SelectedItem = string.IsNullOrWhiteSpace(afterRoute) ? NoRoute : afterRoute;
        }

        private void DestinationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DestinationList.SelectedItem is DestinationItem item)
            {
                DestinationNameTextBox.Text = item.Destination.Name;
                AfterRouteComboBox.SelectedItem = string.IsNullOrWhiteSpace(item.Destination.RouteAfterArrival)
                    ? NoRoute
                    : item.Destination.RouteAfterArrival;
            }
        }

        private void RouteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (RouteList.SelectedItem is MovementRoute route)
            {
                RouteNameTextBox.Text = route.Name;
                AddLog($"ルート「{route.Name}」: " + string.Join(" / ", route.Steps.Take(12).Select(step => step.Describe())) +
                       (route.Steps.Count > 12 ? $" …ほか{route.Steps.Count - 12}" : ""));
            }
        }

        // ------------------------------------------------------------------
        // 目的地
        // ------------------------------------------------------------------

        private void RegisterDestinationButton_Click(object sender, RoutedEventArgs e)
        {
            string name = DestinationNameTextBox.Text.Trim();
            if (name.Length == 0)
            {
                ShowMessage("目的地の名前を入れてください（例: ベイクタウン）。");
                return;
            }

            if (!ApplyMapOptions() || !TryGetFrame(out Mat? frame))
            {
                return;
            }

            using (frame)
            {
                GameScreen screen = Classify(frame!);
                if (_analyzer is not null && screen != GameScreen.Map &&
                    MessageBox.Show(this, $"今の画面はマップと判定されていません（判定: {screen}）。このまま登録しますか？", "目的地の登録",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    return;
                }

                byte[] png;
                try
                {
                    using Mat gray = NavigationImages.ToBaseGray(frame!);
                    using Mat crop = NavigationImages.CropAround(gray, Settings.Map.CursorX, Settings.Map.CursorY, Settings.Map.TemplateSize);
                    png = NavigationImages.EncodePng(crop);
                }
                catch (Exception exception)
                {
                    ShowMessage(exception.Message);
                    return;
                }

                MapDestination? existing = Settings.FindDestination(name);
                MapDestination destination = existing ?? new MapDestination { Name = name };
                destination.TemplatePng = png;
                string place = LinkToAtlas(destination, frame!);
                destination.RouteAfterArrival = SelectedAfterRoute();
                destination.CreatedAt = DateTime.Now;
                if (existing is null)
                {
                    Settings.Destinations.Add(destination);
                }

                AddLog((existing is null ? $"目的地「{name}」を登録しました。" : $"目的地「{name}」の画像を登録し直しました。") + place);
                RefreshLists(selectDestination: name);
            }
        }

        private void UpdateDestinationButton_Click(object sender, RoutedEventArgs e)
        {
            if (DestinationList.SelectedItem is not DestinationItem item)
            {
                ShowMessage("一覧から目的地を選んでください。");
                return;
            }

            string name = DestinationNameTextBox.Text.Trim();
            if (name.Length == 0)
            {
                ShowMessage("目的地の名前を入れてください。");
                return;
            }

            if (name != item.Destination.Name && Settings.FindDestination(name) is not null)
            {
                ShowMessage($"「{name}」という目的地はすでにあります。");
                return;
            }

            item.Destination.Name = name;
            item.Destination.RouteAfterArrival = SelectedAfterRoute();
            AddLog($"目的地「{name}」を更新しました。");
            RefreshLists(selectDestination: name);
        }

        private void DeleteDestinationButton_Click(object sender, RoutedEventArgs e)
        {
            if (DestinationList.SelectedItem is not DestinationItem item ||
                MessageBox.Show(this, $"目的地「{item.Destination.Name}」を削除しますか？", "削除", MessageBoxButton.YesNo, MessageBoxImage.Question)
                != MessageBoxResult.Yes)
            {
                return;
            }

            Settings.Destinations.Remove(item.Destination);
            AddLog($"目的地「{item.Destination.Name}」を削除しました。");
            RefreshLists();
        }

        /// <summary>地図があれば、今のカーソルの地図上の位置とアイコンを目的地に入れる。ログに足す文を返す。</summary>
        private string LinkToAtlas(MapDestination destination, Mat frame)
        {
            if (Settings.Atlas is not MapAtlas atlas)
            {
                destination.MapX = destination.MapY = null;
                destination.IconId = destination.Block = null;
                return "（地図がまだ無いので、地図を作ったときに紐付けます）";
            }

            if (MapNavigator.LocateCursor(frame, atlas, Settings.Map) is not { } located)
            {
                destination.MapX = destination.MapY = null;
                destination.IconId = destination.Block = null;
                return "（今の画面が地図のどこか分からなかったので、地図とは紐付けていません。縮尺を地図と同じにそろえてください）";
            }

            MapNavigator.SetMapPosition(destination, atlas,
                located.Icon is null ? located.Position : new Point2d(located.Icon.X, located.Icon.Y), located.Icon);
            return located.Icon is null
                ? $"（地図の ({located.Position.X:F0}, {located.Position.Y:F0}) ブロック{destination.Block}。近くにアイコンが記録されていません）"
                : $"（地図のアイコン#{located.Icon.Id}・ブロック{destination.Block}）";
        }

        /// <summary>
        /// 地図画像をクリックして目的地を選ぶ。同じ名前の目的地があれば、地図画像の位置とエリアだけ上書きする
        /// （「今のマップ画面で登録」した画像は残り、合わせた後の確認に使う）。
        /// </summary>
        private void PickFromReferenceButton_Click(object sender, RoutedEventArgs e)
        {
            MapReference? reference = MapReference.GetShared(out string? error);
            if (reference is null)
            {
                ShowMessage($"地図画像を読み込めません: {error}");
                return;
            }

            foreach (string warning in reference.Warnings)
            {
                AddLog($"地図画像: {warning}");
            }

            string? initialName = (DestinationList.SelectedItem as DestinationItem)?.Destination.Name ?? DestinationNameTextBox.Text.Trim();
            var picker = new ReferenceMapPickerWindow(reference, Settings.Destinations, initialName) { Owner = this };
            if (picker.ShowDialog() != true || picker.SelectedPosition is not Point2d position)
            {
                return;
            }

            string name = picker.DestinationName;
            MapDestination? existing = Settings.FindDestination(name);
            MapDestination destination = existing ?? new MapDestination { Name = name, RouteAfterArrival = SelectedAfterRoute() };
            destination.ReferenceX = Math.Round(position.X, 1);
            destination.ReferenceY = Math.Round(position.Y, 1);
            destination.Area = picker.SelectedArea;
            if (existing is null)
            {
                Settings.Destinations.Add(destination);
            }

            AddLog($"目的地「{name}」を地図画像の ({position.X:F0}, {position.Y:F0})・{picker.SelectedArea ?? "エリア不明"} にしました。" +
                   (existing is null ? "" : "（登録済みの画像はそのまま残し、合わせた後の確認に使います）"));
            RefreshLists(selectDestination: name);
        }

        private string? SelectedAfterRoute() =>
            AfterRouteComboBox.SelectedItem is string route && route != NoRoute ? route : null;

        private void FlyButton_Click(object sender, RoutedEventArgs e)
        {
            if (DestinationList.SelectedItem is not DestinationItem item)
            {
                ShowMessage("一覧から目的地を選んでください。");
                return;
            }

            MapDestination destination = item.Destination;
            Run($"そらをとぶ: {destination.Name}", (runner, token) => runner.FlyTo(destination, token));
        }

        private void GoToButton_Click(object sender, RoutedEventArgs e)
        {
            if (DestinationList.SelectedItem is not DestinationItem item)
            {
                ShowMessage("一覧から目的地を選んでください。");
                return;
            }

            MapDestination destination = item.Destination;
            Run($"移動: {destination.Name}", (runner, token) => runner.GoTo(destination, token));
        }

        private void TerastalButton_Click(object sender, RoutedEventArgs e)
        {
            string name = TerastalTypeComboBox.SelectedItem as string ?? AnyTerastal;
            string? type = MapTerastal.Types.FirstOrDefault(entry => entry.Name == name).Kind;
            var style = (TravelStyle)Math.Max(0, TerastalStyleComboBox.SelectedIndex);
            GameSettings settings = _mainWindow.Settings;
            Run($"テラスタルへ移動: {name}（{TerastalStyleComboBox.SelectedItem}）", (runner, token) => runner.GoToTerastal(type, style, settings, token));
        }

        // ------------------------------------------------------------------
        // 地図
        // ------------------------------------------------------------------

        private void ScanMapButton_Click(object sender, RoutedEventArgs e)
        {
            if (Settings.Atlas is not null &&
                MessageBox.Show(this, "地図を作り直しますか？（今の地図は置き換わります）", "地図を作る",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            Run("地図を作る", (runner, token) =>
            {
                string zoom = MapNavigationOptions.FormatButtonSequence(Settings.Map.ZoomSequence);
                MapAtlas atlas = runner.ScanMap(zoom, token);
                Dispatcher.Invoke(() => ApplyAtlas(atlas));
            });
        }

        private void NameAtlasButton_Click(object sender, RoutedEventArgs e)
        {
            if (Settings.Atlas is not MapAtlas atlas)
            {
                ShowMessage("まだ地図がありません。「▶ 地図を作る」で作ってください。");
                return;
            }

            bool onlyMissing = atlas.NamedCount > 0 &&
                MessageBox.Show(this, $"名前のあるアイコン（{atlas.NamedCount} 個）は飛ばして、名前の無いものだけ読みますか？\n「いいえ」で全部読み直します。",
                    "札の名前を読む", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
            Run("札の名前を読む", (runner, token) =>
            {
                runner.NameAtlas(atlas, onlyMissing, token);
                Dispatcher.Invoke(() =>
                {
                    foreach (MapIcon icon in atlas.Icons)
                    {
                        AddLog($"  {icon}");
                    }

                    AddLog("札の名前を書き込みました。「プロジェクトに保存」で残ります。");
                    UpdateAtlasText();
                });
            });
        }

        private void ApplyAtlas(MapAtlas atlas)
        {
            Settings.Atlas = atlas;
            AddLog($"地図: {atlas}");
            foreach (MapIcon icon in atlas.Icons)
            {
                AddLog($"  {icon}（一致度 {icon.Score:F2}, {icon.Seen}回）");
            }

            int linked = 0;
            foreach (MapDestination destination in Settings.Destinations)
            {
                if (MapNavigator.LinkDestination(destination, atlas, Settings.Map))
                {
                    linked++;
                    AddLog($"目的地「{destination.Name}」を地図と紐付けました: " +
                           (destination.IconId is int id ? $"アイコン#{id}・ブロック{destination.Block}" : $"ブロック{destination.Block}（近くにアイコンなし）"));
                }
                else
                {
                    destination.MapX = destination.MapY = null;
                    destination.IconId = destination.Block = null;
                    AddLog($"目的地「{destination.Name}」は地図の中に見つからなかったので、紐付けていません（登録し直すと紐付きます）。");
                }
            }

            AddLog(Settings.Destinations.Count == 0
                ? "地図を作りました。「プロジェクトに保存」で残ります。"
                : $"地図を作りました（目的地 {linked}/{Settings.Destinations.Count} 件を紐付け）。「プロジェクトに保存」で残ります。");
            RefreshLists();
            UpdateAtlasText();
        }

        private void UpdateAtlasText()
        {
            AtlasText.Text = Settings.Atlas is MapAtlas atlas
                ? $"地図: {atlas}（縮尺そろえ {(string.IsNullOrEmpty(atlas.ZoomSequence) ? "なし" : atlas.ZoomSequence)}）  ブロックごとのアイコン数 {atlas.DescribeBlocks()}"
                : "地図: まだありません。「▶ 地図を作る」で作ると、目的地探しが速く確実になります（無くても画面に見えるアイコンから探します）。";
        }

        private void SaveAtlasImageButton_Click(object sender, RoutedEventArgs e)
        {
            if (Settings.Atlas is not MapAtlas atlas)
            {
                ShowMessage("まだ地図がありません。「▶ 地図を作る」で作ってください。");
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "地図の画像を保存",
                Filter = "PNG 画像 (*.png)|*.png",
                FileName = "map_atlas.png"
            };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            using Mat image = MapNavigator.RenderAtlas(atlas, Settings.Destinations);
            if (image.Empty() || !Cv2.ImWrite(dialog.FileName, image))
            {
                ShowMessage("地図の画像を保存できませんでした。");
                return;
            }

            AddLog($"地図の画像を保存しました: {dialog.FileName}");
        }

        // ------------------------------------------------------------------
        // ルート
        // ------------------------------------------------------------------

        private void RecordButton_Click(object sender, RoutedEventArgs e)
        {
            if (_recorder is not null)
            {
                StopRecording(save: true);
                return;
            }

            string name = RouteNameTextBox.Text.Trim();
            if (name.Length == 0)
            {
                ShowMessage("ルートの名前を入れてください（例: ベイクタウン→レストラン）。");
                return;
            }

            if (IsRunning)
            {
                ShowMessage("実行中は記録できません。");
                return;
            }

            if (_controllerAccessor() is not SwitchController controller)
            {
                ShowMessage("コントローラーが未接続です。ゲーム操作画面の「Pad」で接続してください。");
                return;
            }

            if (Settings.FindRoute(name) is not null &&
                MessageBox.Show(this, $"ルート「{name}」はすでにあります。記録し直しますか？", "ルートの記録",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            _recordingName = name;
            _recorder = new RouteRecorder(controller);
            _recordingTimer.Start();
            RecordButton.Content = "■ 記録停止";
            CheckpointButton.IsEnabled = true;
            SetRunButtonsEnabled(false);
            // 名前の欄にフォーカスがあると、歩くためのキー（WASD など）が文字として入ってしまうので外す。
            RecordButton.Focus();
            AddLog($"ルート「{name}」の記録を始めました。このアプリの画面を選んだまま、キーボードで操作してください。");
            UpdateRecordingText();
        }

        private void StopRecording(bool save)
        {
            if (_recorder is null)
            {
                return;
            }

            List<RouteStep> steps = _recorder.Stop();
            _recorder.Dispose();
            _recorder = null;
            _recordingTimer.Stop();
            RecordButton.Content = "● 記録開始";
            CheckpointButton.IsEnabled = false;
            RecordingText.Text = string.Empty;
            SetRunButtonsEnabled(true);

            if (!save)
            {
                AddLog("記録をやめました。");
                return;
            }

            if (steps.Count == 0)
            {
                AddLog("操作が記録されていないため、ルートを保存しませんでした。");
                return;
            }

            var route = new MovementRoute { Name = _recordingName, Steps = steps };
            int index = Settings.Routes.FindIndex(existing => existing.Name == _recordingName);
            if (index >= 0)
            {
                Settings.Routes[index] = route;
            }
            else
            {
                Settings.Routes.Add(route);
            }

            AddLog($"ルートを保存しました: {route}");
            RefreshLists(selectRoute: route.Name);
        }

        private void UpdateRecordingText()
        {
            if (_recorder is not null)
            {
                RecordingText.Text = $"記録中「{_recordingName}」 {_recorder.Elapsed:mm\\:ss}  {_recorder.StepCount}ステップ";
            }
        }

        private void CheckpointButton_Click(object sender, RoutedEventArgs e)
        {
            if (_recorder is null || !TryGetFrame(out Mat? frame))
            {
                return;
            }

            using (frame)
            {
                GameScreen screen = Classify(frame!);
                RouteStep checkpoint;
                // フィールドは場所の違い（町の中か外か）を確かめたいので、画面の種類ではなく見た目で比べる。
                if (screen != GameScreen.Unknown && screen != GameScreen.Overworld)
                {
                    // メニューやマップなど判定できる画面は、画面の種類で確かめる（明るさや背景が変わっても合う）。
                    checkpoint = new RouteStep { Kind = RouteStepKind.WaitScreen, Screen = screen };
                }
                else
                {
                    // フィールドなど判定できない画面は、画面全体の見た目で確かめる。
                    using Mat image = NavigationImages.ToCheckpointImage(frame!);
                    checkpoint = new RouteStep { Kind = RouteStepKind.WaitImage, ImagePng = NavigationImages.EncodePng(image) };
                }

                _recorder.AddCheckpoint(checkpoint);
                AddLog($"チェックポイントを追加しました: {checkpoint.Describe()}");
            }

            // ボタンを押したことでこの画面にフォーカスが移っても、続けてキーボードで操作できるようにする。
            Activate();
        }

        private void DeleteRouteButton_Click(object sender, RoutedEventArgs e)
        {
            if (RouteList.SelectedItem is not MovementRoute route ||
                MessageBox.Show(this, $"ルート「{route.Name}」を削除しますか？", "削除", MessageBoxButton.YesNo, MessageBoxImage.Question)
                != MessageBoxResult.Yes)
            {
                return;
            }

            Settings.Routes.Remove(route);
            foreach (MapDestination destination in Settings.Destinations.Where(destination => destination.RouteAfterArrival == route.Name))
            {
                destination.RouteAfterArrival = null;
            }

            AddLog($"ルート「{route.Name}」を削除しました。");
            RefreshLists();
        }

        private void PlayButton_Click(object sender, RoutedEventArgs e)
        {
            if (RouteList.SelectedItem is not MovementRoute route)
            {
                ShowMessage("一覧からルートを選んでください。");
                return;
            }

            Run($"ルート再生: {route.Name}", (runner, token) => runner.PlayRoute(route, token));
        }

        // ------------------------------------------------------------------
        // 実行
        // ------------------------------------------------------------------

        private void Run(string title, Action<NavigationRunner, CancellationToken> action)
        {
            if (IsRunning || _recorder is not null)
            {
                ShowMessage("記録中・実行中は始められません。");
                return;
            }

            if (_isAutomationRunning())
            {
                ShowMessage("AUTO（自動孵化）の実行中です。AUTOを止めてから使ってください。");
                return;
            }

            if (_controllerAccessor() is not SwitchController controller)
            {
                ShowMessage("コントローラーが未接続です。ゲーム操作画面の「Pad」で接続してください。");
                return;
            }

            if (!_mainWindow.IsCapturing)
            {
                ShowMessage("映像がありません。ゲーム操作画面の「Capture board」でキャプチャボードに接続してください。");
                return;
            }

            if (!ApplyMapOptions())
            {
                return;
            }

            EnsureAnalyzer();
            var runner = new NavigationRunner(
                controller,
                _mainWindow.TryCopyLatestFrame,
                _analyzer,
                Settings,
                _mainWindow.ControllerProfile,
                message => Dispatcher.BeginInvoke(() => AddLog(message)));

            var cancellation = new CancellationTokenSource();
            _runCancellation = cancellation;
            SetRunButtonsEnabled(false);
            StopButton.IsEnabled = true;
            AddLog($"{title} を始めます。");

            Task.Run(() => NavigationRunner.RunWithAutomaticMode(controller, () => action(runner, cancellation.Token)))
                .ContinueWith(task =>
                {
                    _runCancellation = null;
                    cancellation.Dispose();
                    if (!IsLoaded)
                    {
                        return;
                    }

                    SetRunButtonsEnabled(true);
                    StopButton.IsEnabled = false;
                    Exception? error = task.Exception?.GetBaseException();
                    switch (error)
                    {
                        case null:
                            AddLog($"{title} が終わりました。");
                            break;
                        case OperationCanceledException:
                            AddLog($"{title} を停止しました。");
                            break;
                        case NavigationException:
                            AddLog($"止めました: {error.Message}");
                            break;
                        default:
                            AddLog($"エラーで止めました: {error.Message}");
                            break;
                    }
                }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void StopButton_Click(object sender, RoutedEventArgs e)
        {
            _runCancellation?.Cancel();
        }

        private void SetRunButtonsEnabled(bool enabled)
        {
            FlyButton.IsEnabled = enabled;
            TerastalButton.IsEnabled = enabled;
            ScanMapButton.IsEnabled = enabled;
            GoToButton.IsEnabled = enabled;
            PlayButton.IsEnabled = enabled;
        }

        // ------------------------------------------------------------------
        // マップの設定
        // ------------------------------------------------------------------

        private void LoadMapOptions()
        {
            MapNavigationOptions map = Settings.Map;
            ZoomSequenceTextBox.Text = MapNavigationOptions.FormatButtonSequence(map.ZoomSequence);
            CursorXTextBox.Text = map.CursorX.ToString();
            CursorYTextBox.Text = map.CursorY.ToString();
            ReferenceScaleTextBox.Text = map.ReferenceScale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>画面のマップ設定を設定に書き込む。正しく読めなければメッセージを出して false。</summary>
        private bool ApplyMapOptions()
        {
            if (!TryParseButtonSequence(ZoomSequenceTextBox.Text, out List<SwitchButton> zoomButtons, out string? error))
            {
                ShowMessage(error!);
                return false;
            }

            if (!int.TryParse(CursorXTextBox.Text.Trim(), out int cursorX) || cursorX < 0 || cursorX >= NavigationImages.BaseWidth ||
                !int.TryParse(CursorYTextBox.Text.Trim(), out int cursorY) || cursorY < 0 || cursorY >= NavigationImages.BaseHeight)
            {
                ShowMessage("カーソル位置（X: 0〜1279, Y: 0〜719）を数字で入れてください。");
                return false;
            }

            if (!double.TryParse(ReferenceScaleTextBox.Text.Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double referenceScale) || referenceScale < 0.5 || referenceScale > 20)
            {
                ShowMessage("地図画像の倍率（0.5〜20、例: 4.4）を数字で入れてください。");
                return false;
            }

            MapNavigationOptions map = Settings.Map;
            map.ReferenceScale = referenceScale;
            map.ZoomSequence = zoomButtons
                .Select(button => new TimedButton { Button = button, PressMilliseconds = 100, WaitAfterMilliseconds = 350 })
                .ToList();
            map.CursorX = cursorX;
            map.CursorY = cursorY;
            return true;
        }

        /// <summary>"ZL*4, ZR" のような書き方を、押すボタンの並びにする。</summary>
        internal static bool TryParseButtonSequence(string text, out List<SwitchButton> buttons, out string? error)
        {
            buttons = new List<SwitchButton>();
            error = null;
            foreach (string rawToken in text.Split(new[] { ',', '、', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = rawToken.Split(new[] { '*', '×' }, 2);
                int count = 1;
                if (!Enum.TryParse(parts[0].Trim(), ignoreCase: true, out SwitchButton button) || button.IsStick() ||
                    (parts.Length == 2 && (!int.TryParse(parts[1].Trim(), out count) || count < 1 || count > 20)))
                {
                    error = $"縮尺そろえの「{rawToken}」が読めません。ボタン名（ZL, ZR など）と回数を「ZL*4, ZR」のように書いてください。";
                    return false;
                }

                buttons.AddRange(Enumerable.Repeat(button, count));
            }

            return true;
        }

        // ------------------------------------------------------------------
        // 共通
        // ------------------------------------------------------------------

        private bool TryGetFrame(out Mat? frame)
        {
            long frameNumber = 0;
            if (!_mainWindow.IsCapturing || !_mainWindow.TryCopyLatestFrame(ref frameNumber, out frame) || frame is null)
            {
                frame = null;
                ShowMessage("映像がありません。ゲーム操作画面の「Capture board」でキャプチャボードに接続してください。");
                return false;
            }

            return true;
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

        private GameScreen Classify(Mat frame)
        {
            EnsureAnalyzer();
            return _analyzer?.Classify(frame).Screen ?? GameScreen.Unknown;
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            ApplyMapOptions();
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
                MessageBox.Show(this, exception.Message, "保存エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void AddLog(string message)
        {
            AppLog.Write($"[移動] {message}");
            string text = LogTextBox.Text + $"{DateTime.Now:HH:mm:ss} {message}{Environment.NewLine}";
            if (text.Length > MaxLogLength)
            {
                text = text[^MaxLogLength..];
            }

            LogTextBox.Text = text;
            LogTextBox.ScrollToEnd();
        }

        private void ShowMessage(string message)
        {
            MessageBox.Show(this, message, "移動", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void NavigationWindow_Closed(object? sender, EventArgs e)
        {
            StopRecording(save: false);
            _runCancellation?.Cancel();
            // 実行中のスレッドが使い終わってから破棄する。
            TemplateVisionAnalyzer? analyzer = _analyzer;
            _analyzer = null;
            if (analyzer is not null)
            {
                Task.Delay(TimeSpan.FromSeconds(3)).ContinueWith(_ => analyzer.Dispose());
            }
        }
    }
}
