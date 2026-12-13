using AutoGameApprication.Controller;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Window = System.Windows.Window;

namespace AutoGameApprication
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly ControlWindow _controlWindow;
        private readonly DispatcherTimer _captureTimer;
        private VideoCapture? _capture;
        private readonly object _frameLock = new();
        private Mat? _currentFrame;
        private long _frameNumber;
        private volatile bool _isCapturing;
        private bool _isRecording;
        private int _recordingFrameIndex;

        public bool IsCapturing => _capture?.IsOpened() == true;

        // 自動化スレッドなど、UIスレッド以外からキャプチャ中かどうかを確認するためのフラグ。
        public bool IsCapturingForBackground => _isCapturing;
        public bool IsRecording => _isRecording;
        public GameSettings Settings { get; set; }

        /// <summary>開いているプロジェクトファイルのパス。未保存なら null。</summary>
        public string? ProjectFilePath { get; set; }

        /// <summary>プロジェクトのゲームタイトルに対応するコントローラー設定。見つからなければ null。</summary>
        public GameControllerProfile? ControllerProfile { get; private set; }
        public string OutputDirectory
        {
            get => Settings.OutputDirectory;
            set => Settings.OutputDirectory = value;
        }

        public MainWindow(GameSettings? settings = null, string? projectFilePath = null)
        {
            Settings = settings ?? new GameSettings();
            ProjectFilePath = projectFilePath;
            LoadControllerProfile();
            InitializeComponent();
            _captureTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(33)
            };
            _captureTimer.Tick += CaptureTimer_Tick;
            // ControlWindow を先に生成するが、Owner の設定と Show は
            // ウィンドウが表示された後（Loaded イベント）に行う
            _controlWindow = new ControlWindow(this);
            Loaded += MainWindow_Loaded;
            Closed += (_, _) => StopCapture();
            AppLog.Write($"ゲーム画面を開始しました: {Settings.GameTitle}");
        }

        /// <summary>Settings のゲームタイトルに合わせてコントローラー設定を読み込み直す。</summary>
        public void LoadControllerProfile()
        {
            ControllerProfile = GameTitleCatalog.Find(Settings);
            if (ControllerProfile is null)
            {
                AppLog.Write($"ゲームタイトル「{Settings.GameTitle}」のコントローラー設定が見つかりません（{GameTitleCatalog.DirectoryPath}）。");
                return;
            }

            // 古い設定ファイル（タイトル名のみ）の場合は識別子を補う
            Settings.GameTitleId = ControllerProfile.Id;
            AppLog.Write($"コントローラー設定を読み込みました: {ControllerProfile.DisplayName}（{ControllerProfile.Buttons.Count}件）");
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // 一度だけ実行する
            Loaded -= MainWindow_Loaded;
            _controlWindow.Owner = this;
            _controlWindow.Show();
            _controlWindow.ShowLogWindow();
        }

        public void ToggleCapture()
        {
            if (IsCapturing)
            {
                StopCapture();
                return;
            }

            (int deviceIndex, string deviceLabel) = ResolveCaptureDevice();
            var capture = new VideoCapture(deviceIndex, VideoCaptureAPIs.DSHOW);
            if (!capture.IsOpened())
            {
                capture.Dispose();
                throw new InvalidOperationException($"キャプチャデバイス「{deviceLabel}」を開けませんでした。接続と選択したデバイスを確認してください。");
            }

            capture.Set(VideoCaptureProperties.FrameWidth, 1920);
            capture.Set(VideoCaptureProperties.FrameHeight, 1080);
            _capture = capture;
            _isCapturing = true;
            _captureTimer.Start();
            AppLog.Write($"キャプチャデバイス「{deviceLabel}」に接続しました。");
        }

        private (int Index, string Label) ResolveCaptureDevice()
        {
            string deviceName = Settings.CaptureDeviceName;
            if (string.IsNullOrWhiteSpace(deviceName))
            {
                // 旧設定ファイル（番号のみ）との互換用
                return (Settings.CaptureDeviceIndex, $"番号{Settings.CaptureDeviceIndex}");
            }

            IReadOnlyList<CaptureDeviceInfo> devices = CaptureDeviceEnumerator.GetVideoInputDevices();
            CaptureDeviceInfo? device = CaptureDeviceEnumerator.FindByName(devices, deviceName, Settings.CaptureDeviceIndex);
            if (device is null)
            {
                throw new InvalidOperationException(
                    $"キャプチャデバイス「{deviceName}」が見つかりません。キャプチャボードが接続されているか確認し、「再取得」を押してデバイスを選び直してください。");
            }

            if (device.Index != Settings.CaptureDeviceIndex)
            {
                AppLog.Write($"キャプチャデバイス「{deviceName}」の番号が{Settings.CaptureDeviceIndex}から{device.Index}に変わっていたため、名前に合わせました。");
                Settings.CaptureDeviceIndex = device.Index;
            }

            return (device.Index, device.DisplayName);
        }

        public void SaveScreenshot()
        {
            using Mat? frame = CopyCurrentFrame();
            if (frame is null || frame.Empty())
            {
                throw new InvalidOperationException("保存できる映像フレームがありません。");
            }

            string directory = Path.Combine(OutputDirectory, "image");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"capture_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            if (!Cv2.ImWrite(path, frame))
            {
                throw new IOException($"スクリーンショットを保存できませんでした: {path}");
            }

            MessageBox.Show(this, $"保存しました。\n{path}", "撮影", MessageBoxButton.OK, MessageBoxImage.Information);
            AppLog.Write($"スクリーンショットを保存しました: {path}");
        }

        public void ToggleRecording()
        {
            if (_isRecording)
            {
                _isRecording = false;
                return;
            }

            if (!IsCapturing)
            {
                throw new InvalidOperationException("録画を開始するには、先にキャプチャボードへ接続してください。");
            }

            Directory.CreateDirectory(Path.Combine(OutputDirectory, "frames"));
            _recordingFrameIndex = 0;
            _isRecording = true;
            AppLog.Write("録画を開始しました。");
        }

        /// <summary>キャプチャボードに未接続なら接続する。接続済みなら何もしない。</summary>
        public void EnsureCapturing()
        {
            if (!IsCapturing)
            {
                ToggleCapture();
            }
        }

        /// <summary>
        /// 画面に表示中の最新フレームのコピーを返す。別スレッドから呼んでよい。
        /// lastFrameNumber より新しいフレームが無ければ false。
        /// </summary>
        public bool TryCopyLatestFrame(ref long lastFrameNumber, out Mat? frame)
        {
            lock (_frameLock)
            {
                if (_currentFrame is null || _currentFrame.Empty() || _frameNumber == lastFrameNumber)
                {
                    frame = null;
                    return false;
                }

                lastFrameNumber = _frameNumber;
                frame = _currentFrame.Clone();
                return true;
            }
        }

        private Mat? CopyCurrentFrame()
        {
            lock (_frameLock)
            {
                return _currentFrame?.Clone();
            }
        }

        private void CaptureTimer_Tick(object? sender, EventArgs e)
        {
            if (_capture is null)
            {
                return;
            }

            using var frame = new Mat();
            if (!_capture.Read(frame) || frame.Empty())
            {
                return;
            }

            lock (_frameLock)
            {
                _currentFrame?.Dispose();
                _currentFrame = frame.Clone();
                _frameNumber++;
            }

            GameScreen.Source = BitmapSourceConverter.ToBitmapSource(frame);

            if (_isRecording)
            {
                string path = Path.Combine(
                    OutputDirectory,
                    "frames",
                    $"frame_{_recordingFrameIndex++:D5}.png");
                Cv2.ImWrite(path, frame);
            }
        }

        private void StopCapture()
        {
            bool wasCapturing = _capture is not null;
            bool wasRecording = _isRecording;
            _captureTimer.Stop();
            _isCapturing = false;
            _isRecording = false;
            _capture?.Release();
            _capture?.Dispose();
            _capture = null;
            if (wasRecording)
            {
                AppLog.Write("アプリ終了時に録画を停止しました。");
            }
            if (wasCapturing)
            {
                AppLog.Write("キャプチャボードの接続を終了しました。");
            }
            lock (_frameLock)
            {
                _currentFrame?.Dispose();
                _currentFrame = null;
            }

            GameScreen.Source = null;
        }
    }
}