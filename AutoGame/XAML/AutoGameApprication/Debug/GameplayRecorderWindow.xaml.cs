using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AutoGameApprication.Dataset;
using Window = System.Windows.Window;

namespace AutoGameApprication
{
    /// <summary>
    /// Debug ビルド専用。AI（模倣学習）用に、ゲーム画面とコントローラー入力をセットで記録する画面。
    /// 記録そのものは Dataset/GameplayRecorder が行う。
    /// </summary>
    public partial class GameplayRecorderWindow : Window
    {
        private static readonly (string Text, int Width, int Height)[] SizeChoices =
        {
            ("640×360（おすすめ）", 640, 360),
            ("960×540", 960, 540),
            ("1280×720", 1280, 720),
            ("元のサイズ", 0, 0),
        };

        private static readonly int[] FpsChoices = { 5, 10, 15, 30 };
        private static readonly Brush RecordingBrush = new SolidColorBrush(Color.FromRgb(0xC0, 0x39, 0x2B));

        private readonly MainWindow _mainWindow;
        private readonly DispatcherTimer _statsTimer;
        private GameplayRecorder? _recorder;
        private string? _lastDirectory;

        public GameplayRecorderWindow(MainWindow mainWindow)
        {
            _mainWindow = mainWindow;
            InitializeComponent();

            LabelComboBox.ItemsSource = GameplayLabels.All;
            LabelComboBox.SelectedItem = GameplayLabels.Default;
            SizeComboBox.ItemsSource = SizeChoices.Select(choice => choice.Text).ToList();
            SizeComboBox.SelectedIndex = 0;
            FpsComboBox.ItemsSource = FpsChoices.Select(fps => $"{fps}枚/秒").ToList();
            FpsComboBox.SelectedIndex = Array.IndexOf(FpsChoices, 10);

            _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _statsTimer.Tick += (_, _) => UpdateStats();
            Closed += (_, _) => StopRecording();
            UpdateControls();
        }

        /// <summary>記録中かどうか。</summary>
        public bool IsRecording => _recorder?.IsRunning == true;

        private GameplayLabel SelectedLabel => LabelComboBox.SelectedItem as GameplayLabel ?? GameplayLabels.Default;

        private string DatasetRoot => Path.Combine(_mainWindow.OutputDirectory, "dataset");

        private void StartStopButton_Click(object sender, RoutedEventArgs e)
        {
            if (IsRecording)
            {
                StopRecording();
                return;
            }

            try
            {
                StartRecording();
            }
            catch (Exception exception)
            {
                AppLog.Write($"AI学習用の記録を開始できませんでした: {exception.Message}");
                MessageBox.Show(this, exception.Message, "記録エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void StartRecording()
        {
            if (!_mainWindow.IsCapturing)
            {
                throw new InvalidOperationException("記録を開始するには、先にキャプチャボードへ接続してください。");
            }

            (string _, int width, int height) = SizeChoices[Math.Max(0, SizeComboBox.SelectedIndex)];
            var options = new GameplayRecordingOptions
            {
                FramesPerSecond = FpsChoices[Math.Max(0, FpsComboBox.SelectedIndex)],
                Width = width,
                Height = height,
                SkipWhenNoController = SkipNoControllerCheck.IsChecked == true
            };

            var recorder = new GameplayRecorder(
                _mainWindow.OutputDirectory,
                SelectedLabel,
                options,
                _mainWindow.TryCopyLatestFrame,
                _mainWindow.Settings);
            recorder.Start();
            _recorder = recorder;
            _lastDirectory = recorder.DirectoryPath;
            _statsTimer.Start();
            UpdateControls();
            UpdateStats();
        }

        private void StopRecording()
        {
            if (_recorder is null)
            {
                return;
            }

            _statsTimer.Stop();
            _recorder.Dispose();
            UpdateStats();
            _recorder = null;
            UpdateControls();
        }

        private void LabelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            LabelDescriptionText.Text = SelectedLabel.Description;
            _recorder?.SetLabel(SelectedLabel);
        }

        private void SuccessButton_Click(object sender, RoutedEventArgs e) => EndEpisode("success");

        private void FailureButton_Click(object sender, RoutedEventArgs e) => EndEpisode("failure");

        private void SplitButton_Click(object sender, RoutedEventArgs e) => EndEpisode(string.Empty);

        private void EndEpisode(string outcome)
        {
            if (_recorder is null)
            {
                return;
            }

            int episode = _recorder.Episode;
            _recorder.EndEpisode(outcome);
            string result = GameplayRecorder.OutcomeText(outcome);
            StateText.Text = $"{episode + 1}回目を区切りました{(result.Length > 0 ? $"（{result}）" : string.Empty)}";
            UpdateStats();
        }

        private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
        {
            string folder = _lastDirectory is not null && Directory.Exists(_lastDirectory) ? _lastDirectory : DatasetRoot;
            try
            {
                Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
            }
            catch (Exception exception)
            {
                MessageBox.Show(this, exception.Message, "フォルダを開けませんでした", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void UpdateControls()
        {
            bool recording = IsRecording;
            StartStopButton.Content = recording ? "■ 記録停止" : "● 記録開始";
            StartStopButton.Foreground = recording ? RecordingBrush : Brushes.Black;
            SizeComboBox.IsEnabled = !recording;
            FpsComboBox.IsEnabled = !recording;
            SkipNoControllerCheck.IsEnabled = !recording;
            SuccessButton.IsEnabled = recording;
            FailureButton.IsEnabled = recording;
            SplitButton.IsEnabled = recording;
            FolderText.Text = recording && _recorder is not null ? _recorder.DirectoryPath : DatasetRoot;
            FolderText.ToolTip = FolderText.Text;
            if (!recording && _lastDirectory is null)
            {
                StateText.Text = "停止中";
            }
        }

        private void UpdateStats()
        {
            if (_recorder is null)
            {
                return;
            }

            GameplayRecorder recorder = _recorder;
            TimeSpan elapsed = recorder.Elapsed;
            if (recorder.IsRunning)
            {
                StateText.Text = $"記録中 {elapsed:hh\\:mm\\:ss}　入力: {recorder.CurrentSourceText}";
                StateText.Foreground = RecordingBrush;
            }
            else
            {
                StateText.Text = $"記録を終了しました（{elapsed:hh\\:mm\\:ss}）";
                StateText.Foreground = Brushes.Black;
            }

            double megabytes = recorder.BytesWritten / 1024.0 / 1024.0;
            string skipped = recorder.SkippedFrames > 0 ? $"　未接続で保存しなかった画像: {recorder.SkippedFrames}枚" : string.Empty;
            string errors = recorder.ErrorCount > 0 ? $"　保存エラー: {recorder.ErrorCount}回（ログを確認してください）" : string.Empty;
            StatsText.Text = $"画像: {recorder.FrameCount}枚（{megabytes:0.0} MB）　入力の変化: {recorder.InputEventCount}回　区切り: {recorder.Episode}回{skipped}{errors}";
        }
    }
}
