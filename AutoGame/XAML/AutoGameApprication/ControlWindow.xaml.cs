using AutoGameApprication.Recording;
using AutoGameApprication.Layout;
using AutoGameApprication.Projects;
using Microsoft.Win32;
using System.IO;
using System.IO.Ports;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Window = System.Windows.Window;

namespace AutoGameApprication
{
    public partial class ControlWindow : Window, ISlotWindow
    {
        public LayoutSlot Slot => LayoutSlot.Control;

        private readonly MainWindow _mainWindow;
        private Navigation.NavigationWindow? _navigationWindow;
        private SwitchController? _switchController;
        /// <summary>スカーレット・バイオレットの AUTO 画面。</summary>
        private AutoGameWindow? _autoGameWindow;

        /// <summary>ソード・シールドの AUTO 画面。</summary>
        private Swsh.SwshAutoWindow? _swshAutoWindow;

        private bool IsSwordShield => Controller.GameTitleCatalog.IsSwordShield(_mainWindow.Settings.GameTitleId, _mainWindow.Settings.GameTitle);

        private readonly Controller.KeepAwakeService _keepAwake;
        private readonly DispatcherTimer _lampTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
        private bool _updatingComPorts;
        private bool _updatingCaptureDevices;

        public ControlWindow(MainWindow mainWindow)
        {
            _mainWindow = mainWindow;
            InitializeComponent();
            ControllerPad.Attach(() => _switchController);
            _keepAwake = new Controller.KeepAwakeService(() => _switchController);
            ApplyKeepAwakeSetting();
            RefreshGameTitleLabel();
            RefreshOutputDirectoryLabel();
            RefreshComPorts(_mainWindow.Settings.ComPortName);
            RefreshCaptureDevices();
            VideoRecorder.Failed += OnRecordingFailed;
            // 自動でつないだ時や、機器が抜けて切れた時も合うように、実際の状態を見てランプを光らせる。
            _lampTimer.Tick += (_, _) => RefreshLamps();
            _lampTimer.Start();
            StartDiscordBot();
            Closed += (_, _) =>
            {
                EggHatching.DiscordBot.Instance.Shutdown();
                _lampTimer.Stop();
                VideoRecorder.Failed -= OnRecordingFailed;
                _keepAwake.Dispose();
                CloseDebugWindows();
                _navigationWindow?.Close();
                _autoGameWindow?.StopAutomation();
                StopManualControl();
                SaveProjectOnClose();
            };
            AppLog.Write($"設定を読み込みました: {_mainWindow.Settings.GameTitle}");
        }

        /// <summary>つながっている間だけ、「Pad」と「Capture board」のランプを青緑に光らせる。</summary>
        private void RefreshLamps()
        {
            PadButton.Tag = _switchController is null ? null : "On";
            CaptureBoardButton.Tag = _mainWindow.IsReceivingVideo ? "On" : null;
        }

        private void ArrangeWindowsMenuItem_Click(object sender, RoutedEventArgs e) => WindowArranger.ArrangeAll();

        private void AutoButton_Click(object sender, RoutedEventArgs e)
        {
            ShowAutoWindow();
        }

        private void ManualButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_autoGameWindow?.IsRunning == true)
                {
                    _autoGameWindow.StopAutomation();
                }

                if (IsFieldRouteRunning)
                {
                    _autoGameWindow!.StopFieldSearch();
                    StatusText.Text = "色違い探しの操作を止めています。止まったらもう一度押してください";
                    return;
                }

                ToggleManualControl();
                StatusText.Text = _switchController is null
                    ? "コントローラーの接続を終了しました"
                    : $"{_mainWindow.Settings.ComPortName}を開いて送信中（下のボタンとキーボードで操作できます）";
            }
            catch (Exception exception)
            {
                AppLog.Write($"コントローラー接続エラー: {exception.Message}");
                StatusText.Text = $"コントローラー接続エラー: {exception.Message}";
                ShowOperationError(exception);
            }
        }

        private void ConnectButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _mainWindow.ToggleCapture();
                StatusText.Text = _mainWindow.IsCapturing
                    ? "キャプチャボードに接続しました"
                    : "キャプチャボードの接続を終了しました";
            }
            catch (Exception exception)
            {
                AppLog.Write($"キャプチャボード接続エラー: {exception.Message}");
                ShowOperationError(exception);
            }
        }

        private void CaptureButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _mainWindow.SaveScreenshot();
                StatusText.Text = "スクリーンショットを保存しました";
            }
            catch (Exception exception)
            {
                AppLog.Write($"撮影エラー: {exception.Message}");
                ShowOperationError(exception);
            }
        }

        private async void RecordingButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!_mainWindow.IsRecording)
                {
                    _mainWindow.StartRecording();
                    StatusText.Text = "録画中";
                    return;
                }

                StatusText.Text = "動画を保存しています…";
                string? path = await _mainWindow.StopRecordingAsync();
                StatusText.Text = path is null ? "動画を保存できませんでした" : "録画を停止しました";
                MessageBox.Show(
                    this,
                    path is null ? "動画を保存できませんでした。理由はログを確認してください。" : $"動画を保存しました。\n{path}",
                    "録画",
                    MessageBoxButton.OK,
                    path is null ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }
            catch (Exception exception)
            {
                AppLog.Write($"録画エラー: {exception.Message}");
                ShowOperationError(exception);
            }
        }

        /// <summary>「Rec」ボタンの録画が途中で失敗したら、止めるまで待たずに知らせる。</summary>
        private void OnRecordingFailed(VideoRecorder recorder, string reason) => Dispatcher.BeginInvoke(() =>
        {
            if (_mainWindow.ClearFailedRecording(recorder))
            {
                StatusText.Text = $"録画できていません: {reason}";
            }
        });

        private void OpenSettingsMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "プロジェクトを開く",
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
                GameSettings settings = ProjectStore.Load(dialog.FileName);

                if (_switchController is not null)
                {
                    StopManualControl();
                }

                // 開いていたプロジェクトの変更を失わないよう、切り替える前に保存する
                SaveProjectOnClose();

                // ゲームが変わる時は、前のゲームの AUTO 画面を閉じる。閉じる時に入力を設定へ書きこむので、設定を入れかえる前に行う。
                if (Controller.GameTitleCatalog.IsSwordShield(settings.GameTitleId, settings.GameTitle) != IsSwordShield)
                {
                    _autoGameWindow?.Close();
                    _swshAutoWindow?.Close();
                }

                _mainWindow.Settings = settings;
                _mainWindow.ProjectFilePath = dialog.FileName;
                _mainWindow.LoadControllerProfile();
                ProjectStore.AddRecentProject(dialog.FileName, settings);
                _autoGameWindow?.LoadFromSettings();
                ApplyKeepAwakeSetting();
                RefreshGameTitleLabel();
                RefreshOutputDirectoryLabel();
                RefreshComPorts(settings.ComPortName);
                RefreshCaptureDevices();
                AppLog.Write($"プロジェクトを開きました: {dialog.FileName} ({settings.GameTitle})");
                StatusText.Text = $"プロジェクトを読み込みました: {settings.ProjectName}（{settings.GameTitle}）";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                AppLog.Write($"設定ファイルを開けませんでした: {exception.Message}");
                ShowOperationError(exception);
            }
        }

        private void SaveSettingsMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_mainWindow.ProjectFilePath))
            {
                SaveSettingsAsMenuItem_Click(sender, e);
                return;
            }

            SaveSettingsToFile(_mainWindow.ProjectFilePath);
        }

        private void SaveSettingsAsMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Title = "プロジェクトを保存",
                Filter = ProjectStore.SaveFileFilter,
                DefaultExt = ProjectStore.FileExtension,
                AddExtension = true,
                FileName = $"{ProjectStore.MakeSafeFileName(GetProjectName())}{ProjectStore.FileExtension}",
                OverwritePrompt = true,
                InitialDirectory = ProjectStore.DialogInitialDirectory
            };

            if (dialog.ShowDialog(this) == true)
            {
                SaveSettingsToFile(dialog.FileName);
            }
        }

        private void SaveSettingsToFile(string filePath)
        {
            _autoGameWindow?.ApplyToSettings();
            try
            {
                ProjectStore.Save(_mainWindow.Settings, filePath);
                _mainWindow.ProjectFilePath = filePath;
                ProjectStore.AddRecentProject(filePath, _mainWindow.Settings);
                RefreshGameTitleLabel();
                AppLog.Write($"設定ファイルを保存しました: {filePath}");
                StatusText.Text = $"設定を保存しました: {Path.GetFileName(filePath)}";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"設定ファイルを保存できませんでした: {exception.Message}");
                ShowOperationError(exception);
            }
        }

        private void SaveLogMenuItem_Click(object sender, RoutedEventArgs e)
        {
            string directory = Path.Combine(_mainWindow.OutputDirectory, "log");
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"ログ保存フォルダーを作れませんでした: {exception.Message}");
            }

            var dialog = new SaveFileDialog
            {
                Title = "ログを保存",
                Filter = "テキストファイル (*.txt)|*.txt|すべてのファイル (*.*)|*.*",
                DefaultExt = ".txt",
                AddExtension = true,
                FileName = $"autogame_log_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
                InitialDirectory = Directory.Exists(directory) ? directory : _mainWindow.OutputDirectory,
                OverwritePrompt = true
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                AppLog.SaveToFile(dialog.FileName);
                AppLog.Write($"ログを保存しました: {dialog.FileName}");
                StatusText.Text = $"ログを保存しました: {Path.GetFileName(dialog.FileName)}";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"ログを保存できませんでした: {exception.Message}");
                ShowOperationError(exception);
            }
        }

        /// <summary>Debugビルドでは Debug メニューを追加し、ログ画面を開く。リリースビルドでは何もしない。</summary>
        internal void OnShownByMainWindow()
        {
            InitializeDebugFeatures();
        }

        // Debug/ControlWindow.Debug.cs（Debugビルドのときだけコンパイルされる）で実装する。
        partial void InitializeDebugFeatures();

        partial void CloseDebugWindows();

        /// <summary>AUTO（自動孵化）か、色違い探しのルート再生が動いているか。</summary>
        internal bool IsAutomationRunning => _autoGameWindow?.IsRunning == true || IsFieldRouteRunning;

        internal bool IsFieldRouteRunning => _autoGameWindow?.IsFieldSearchOperating == true;

        /// <summary>Manual で接続中のコントローラー。未接続なら null。</summary>
        internal SwitchController? ManualController => _switchController;

        private void ComPortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingComPorts || ComPortComboBox.SelectedItem is not string portName)
            {
                return;
            }

            if (_switchController is not null)
            {
                StopManualControl();
                StatusText.Text = "COMポート変更のためコントローラーの接続を終了しました";
            }

            _mainWindow.Settings.ComPortName = portName;
            AppLog.Write($"使用COMポートを変更しました: {portName} (115200 bps)");
        }

        private void RefreshComPortsButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshComPorts(_mainWindow.Settings.ComPortName);
            StatusText.Text = ComPortComboBox.Items.Count == 0
                ? "COMポートが見つかりません。接続を確認して再取得してください"
                : $"COMポート候補を再取得しました（{ComPortComboBox.Items.Count}件）";
        }

        private void CaptureDeviceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingCaptureDevices || CaptureDeviceComboBox.SelectedItem is not CaptureDeviceInfo device)
            {
                return;
            }

            _mainWindow.Settings.CaptureDeviceName = device.Name;
            _mainWindow.Settings.CaptureDeviceIndex = device.Index;
            AppLog.Write($"キャプチャデバイスを変更しました: {device.DisplayName}");
            if (_mainWindow.IsCapturing)
            {
                StatusText.Text = "キャプチャデバイスは次回の接続から切り替わります（一度「Capture board」を押して切断してください）";
            }
        }

        private void RefreshCaptureDevicesButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshCaptureDevices();
            StatusText.Text = CaptureDeviceComboBox.Items.Count == 0
                ? "映像デバイスが見つかりません。キャプチャボードの接続を確認して再取得してください"
                : $"映像デバイス候補を再取得しました（{CaptureDeviceComboBox.Items.Count}件）";
        }

        private void ApplyKeepAwakeSetting()
        {
            KeepAwakeCheckBox.IsChecked = _mainWindow.Settings.KeepAwake;
            _keepAwake.SetEnabled(_mainWindow.Settings.KeepAwake);
        }

        private void KeepAwakeCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            bool enabled = KeepAwakeCheckBox.IsChecked == true;
            if (_mainWindow.Settings.KeepAwake == enabled)
            {
                return;
            }

            _mainWindow.Settings.KeepAwake = enabled;
            _keepAwake.SetEnabled(_mainWindow.Settings.KeepAwake);
            StatusText.Text = !_mainWindow.Settings.KeepAwake
                ? "スリープ防止をオフにしました"
                : _switchController is null
                    ? "スリープ防止をオンにしました（「Pad」でつなぐと動きます）"
                    : "スリープ防止をオンにしました";
        }

        private void ChangeOutputDirectoryButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Capture先フォルダーを選択",
                FolderName = Directory.Exists(_mainWindow.OutputDirectory)
                    ? _mainWindow.OutputDirectory
                    : Environment.CurrentDirectory
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            _mainWindow.OutputDirectory = dialog.FolderName;
            RefreshOutputDirectoryLabel();
            StatusText.Text = "Capture先を変更しました";
            AppLog.Write($"Capture先を変更しました: {_mainWindow.OutputDirectory}");
        }

        private void ResetOutputDirectoryButton_Click(object sender, RoutedEventArgs e)
        {
            _mainWindow.OutputDirectory = Environment.CurrentDirectory;
            RefreshOutputDirectoryLabel();
            StatusText.Text = "Capture先をDefaultに戻しました";
            AppLog.Write($"Capture先をDefaultに戻しました: {_mainWindow.OutputDirectory}");
        }

        private void RefreshOutputDirectoryLabel()
        {
            OutputDirectoryLabel.Text = $"保存先: {_mainWindow.OutputDirectory}";
        }

        private void RefreshComPorts(string selectedPort)
        {
            _updatingComPorts = true;
            try
            {
                ComPortComboBox.Items.Clear();
                string[] detectedPorts = SerialPort.GetPortNames()
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                foreach (string portName in detectedPorts)
                {
                    ComPortComboBox.Items.Add(portName);
                }

                ComPortComboBox.SelectedItem = detectedPorts.FirstOrDefault(
                    portName => string.Equals(portName, selectedPort, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                _updatingComPorts = false;
            }

            ComPortInfoText.Text = ComPortComboBox.Items.Count == 0
                ? "COMポート未検出"
                : "115200 bps / 8N1";
        }

        private void RefreshCaptureDevices()
        {
            GameSettings settings = _mainWindow.Settings;
            IReadOnlyList<CaptureDeviceInfo> devices;
            try
            {
                devices = CaptureDeviceEnumerator.GetVideoInputDevices();
            }
            catch (Exception exception) when (exception is COMException or InvalidCastException)
            {
                AppLog.Write($"映像デバイス一覧を取得できませんでした: {exception.Message}");
                devices = Array.Empty<CaptureDeviceInfo>();
            }

            _updatingCaptureDevices = true;
            try
            {
                CaptureDeviceComboBox.Items.Clear();
                foreach (CaptureDeviceInfo device in devices)
                {
                    CaptureDeviceComboBox.Items.Add(device);
                }

                // 名前で選択。旧設定（名前なし）の場合は番号で選択し、名前を補完する。
                CaptureDeviceInfo? selected = string.IsNullOrWhiteSpace(settings.CaptureDeviceName)
                    ? devices.FirstOrDefault(device => device.Index == settings.CaptureDeviceIndex)
                    : CaptureDeviceEnumerator.FindByName(devices, settings.CaptureDeviceName, settings.CaptureDeviceIndex);
                CaptureDeviceComboBox.SelectedItem = selected;
                if (selected is not null)
                {
                    settings.CaptureDeviceName = selected.Name;
                    settings.CaptureDeviceIndex = selected.Index;
                }
                else if (!string.IsNullOrWhiteSpace(settings.CaptureDeviceName))
                {
                    AppLog.Write($"設定のキャプチャデバイス「{settings.CaptureDeviceName}」が見つかりません。接続を確認して再取得してください。");
                }
            }
            finally
            {
                _updatingCaptureDevices = false;
            }

            AppLog.Write(devices.Count == 0
                ? "映像デバイスが見つかりませんでした。"
                : $"映像デバイス: {string.Join(", ", devices.Select(device => device.DisplayName))}");
        }

        private void ToggleManualControl()
        {
            if (_switchController is not null)
            {
                StopManualControl();
                return;
            }

            ConnectController();
        }

        /// <summary>接続中のコントローラーを返す。未接続なら、選んである COM ポートにつなぐ（AUTO の開始時に使う）。</summary>
        private SwitchController EnsureControllerConnected()
        {
            if (_switchController is not null)
            {
                return _switchController;
            }

            if (ComPortComboBox.SelectedItem is null)
            {
                // アプリを開いた後に機器を挿した時のために、設定のポートを探し直す。
                RefreshComPorts(_mainWindow.Settings.ComPortName);
            }

            SwitchController controller;
            try
            {
                controller = ConnectController();
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"コントローラーにつなげませんでした: {exception.Message}", exception);
            }

            StatusText.Text = $"AUTOの開始に合わせて{_mainWindow.Settings.ComPortName}のコントローラーにつなぎました";
            return controller;
        }

        private SwitchController ConnectController()
        {
            if (ComPortComboBox.SelectedItem is not string portName)
            {
                throw new InvalidOperationException(
                    $"使用可能なCOMポートが選択されていません。現在の設定は{_mainWindow.Settings.ComPortName}です。機器を接続して「再取得」を押し、検出されたポートを選択してください。");
            }

            var controller = new SwitchController(portName, ControllerPad.Input);
            controller.Disconnected += (_, _) =>
            {
                if (ReferenceEquals(_switchController, controller))
                {
                    _switchController = null;
                    StatusText.Text = "コントローラーが切断されました";
                    AppLog.Write("コントローラーが切断されました。");
                }
            };
            controller.Start();
            _switchController = controller;
            AppLog.Write($"{portName}を開き、115200bps / 8N1でコントローラーへのデータ送信を開始しました。");
            return controller;
        }

        private void StopManualControl()
        {
            _switchController?.Dispose();
            if (_switchController is not null)
            {
                AppLog.Write("コントローラーの接続を終了しました。");
            }
            _switchController = null;
        }

        /// <summary>プロジェクトのゲームに合わせた AUTO 画面を開く。</summary>
        private void ShowAutoWindow()
        {
            if (IsSwordShield)
            {
                ShowSwshAutoWindow();
            }
            else
            {
                ShowAutoGameWindow();
            }
        }

        private void ShowSwshAutoWindow()
        {
            if (_swshAutoWindow is null)
            {
                _swshAutoWindow = new Swsh.SwshAutoWindow { Owner = _mainWindow };
                _swshAutoWindow.Closed += (_, _) => _swshAutoWindow = null;
                WindowArranger.Arrange(_swshAutoWindow);
            }

            if (!_swshAutoWindow.IsVisible)
            {
                _swshAutoWindow.Show();
            }
            else
            {
                _swshAutoWindow.Activate();
            }
        }

        /// <summary>スカーレット・バイオレットの AUTO 画面を開く。</summary>
        private void ShowAutoGameWindow()
        {
            if (_autoGameWindow is null)
            {
                _autoGameWindow = new AutoGameWindow(
                    _mainWindow,
                    EnsureControllerConnected)
                {
                    Owner = _mainWindow
                };
                _autoGameWindow.Closed += (_, _) => _autoGameWindow = null;
                WindowArranger.Arrange(_autoGameWindow);
            }

            if (!_autoGameWindow.IsVisible)
            {
                _autoGameWindow.Show();
            }
            else
            {
                _autoGameWindow.Activate();
            }
        }

        private void NavigationMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_navigationWindow is null)
            {
                _navigationWindow = new Navigation.NavigationWindow(_mainWindow, () => _switchController, () => IsAutomationRunning)
                {
                    Owner = _mainWindow
                };
                _navigationWindow.Closed += (_, _) => _navigationWindow = null;
            }

            if (!_navigationWindow.IsVisible)
            {
                _navigationWindow.Show();
            }
            else
            {
                _navigationWindow.Activate();
            }
        }

        private void FieldSearchMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (IsSwordShield)
            {
                StatusText.Text = "フィールドの色違い探しは、スカーレット・バイオレットのプロジェクトで使えます";
                return;
            }

            ShowAutoGameWindow();
            _autoGameWindow!.ShowFieldSearch();
        }

        internal void ShowStatus(string text)
        {
            StatusText.Text = text;
        }

        private void ShowOperationError(Exception exception)
        {
            MessageBox.Show(this, exception.Message, "操作エラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private string GetProjectName()
        {
            return string.IsNullOrWhiteSpace(_mainWindow.Settings.ProjectName)
                ? _mainWindow.Settings.GameTitle
                : _mainWindow.Settings.ProjectName;
        }

        private void RefreshGameTitleLabel()
        {
            GameSettings settings = _mainWindow.Settings;
            GameTitleLabel.Text = string.IsNullOrWhiteSpace(settings.ProjectName)
                ? settings.GameTitle
                : $"{settings.ProjectName}（{settings.GameTitle}）";
        }

        /// <summary>保存先のあるプロジェクトは、閉じるときに自動で保存する。</summary>
        private void SaveProjectOnClose()
        {
            string? filePath = _mainWindow.ProjectFilePath;
            _autoGameWindow?.ApplyToSettings();
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            try
            {
                ProjectStore.Save(_mainWindow.Settings, filePath);
                ProjectStore.AddRecentProject(filePath, _mainWindow.Settings);
                AppLog.Write($"プロジェクトを保存しました: {filePath}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"プロジェクトを保存できませんでした: {exception.Message}");
            }
        }
    }
}
