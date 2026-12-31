using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using AutoGameApprication.Layout;
using AutoGameApprication.Recording;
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
    public partial class MainWindow : Window, ISlotWindow
    {
        private readonly ControlWindow _controlWindow;
        private readonly DispatcherTimer _captureTimer;
        private VideoCapture? _capture;
        private long _lastFrameTick;
        private readonly object _frameLock = new();
        private Mat? _currentFrame;
        private long _frameNumber;
        private volatile bool _isCapturing;
        private VideoRecorder? _recorder;
        private readonly AppScreenComposer _screenComposer;

        // 映っている画面のタイトル判定（プロジェクトと違うタイトルなら警告する）
        private static readonly TimeSpan TitleCheckInterval = TimeSpan.FromSeconds(2);
        private GameTitleDetector? _titleDetector;
        private bool _titleDetectorLoaded;
        private bool _titleCheckRunning;
        private DateTime _lastTitleCheck = DateTime.MinValue;
        private readonly HashSet<string> _reportedTitleIds = new(StringComparer.OrdinalIgnoreCase);

        public LayoutSlot Slot => LayoutSlot.Game;

        public bool IsCapturing => _capture?.IsOpened() == true;

        /// <summary>
        /// キャプチャボードから映像が届いているか。機器が抜けても IsCapturing は true のままのことがあるので、
        /// 最後に映像が届いた時刻も見る。
        /// </summary>
        public bool IsReceivingVideo => IsCapturing && Environment.TickCount64 - _lastFrameTick < 3000;

        // 自動化スレッドなど、UIスレッド以外からキャプチャ中かどうかを確認するためのフラグ。
        public bool IsCapturingForBackground => _isCapturing;
        public bool IsRecording => _recorder is not null;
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
            _screenComposer = new AppScreenComposer(this);
            // ControlWindow を先に生成するが、Owner の設定と Show は
            // ウィンドウが表示された後（Loaded イベント）に行う
            _controlWindow = new ControlWindow(this);
            WindowArranger.Arrange(this);
            WindowArranger.Arrange(_controlWindow);
            Loaded += MainWindow_Loaded;
            Closed += (_, _) =>
            {
                StopCapture();
                // 途中で終わると再生できないファイルになるので、録画中の動画（自動孵化のものも）を閉じ終わるまで待つ
                _screenComposer.Stop();
                VideoRecorder.StopAll(TimeSpan.FromSeconds(15));
                // 判定中なら別スレッドが画像を使っているので破棄しない（アプリ終了時に解放される）
                if (!_titleCheckRunning)
                {
                    _titleDetector?.Dispose();
                }

                _titleDetector = null;
            };
            AppLog.Write($"ゲーム画面を開始しました: {Settings.GameTitle}");
        }

        /// <summary>Settings のゲームタイトルに合わせてコントローラー設定を読み込み直す。</summary>
        public void LoadControllerProfile()
        {
            ControllerProfile = GameTitleCatalog.Find(Settings.GameTitleId, Settings.GameTitle);
            _reportedTitleIds.Clear();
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
            _controlWindow.OnShownByMainWindow();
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
            _lastFrameTick = Environment.TickCount64;
            _captureTimer.Start();
            _reportedTitleIds.Clear();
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

        /// <summary>アプリの画面を動画（mp4）に録画し始める。保存先のパスを返す。</summary>
        public string StartRecording()
        {
            if (!IsCapturing)
            {
                throw new InvalidOperationException("録画を開始するには、先にキャプチャボードへ接続してください。");
            }

            string path = Path.Combine(VideoDirectory, $"録画_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");
            _recorder = StartVideo(path);
            AppLog.Write($"録画を開始しました: {path}");
            return path;
        }

        /// <summary>アプリの画面（ゲーム画面・ログ・AUTO・ゲーム操作）を 1 枚にまとめて録画し始める。別スレッドから呼んでよい。</summary>
        public VideoRecorder StartVideo(string path) => VideoRecorder.Start(path, _screenComposer.TryCopyFrame);

        /// <summary>このウィンドウの中で、ゲームの映像が映っている場所。映像が無ければ Empty。</summary>
        internal System.Windows.Rect GameScreenBounds =>
            GameScreen.Source is null || GameScreen.ActualWidth < 1
                ? System.Windows.Rect.Empty
                : GameScreen.TransformToAncestor(this).TransformBounds(new System.Windows.Rect(GameScreen.RenderSize));

        /// <summary>「Rec」ボタンの録画が失敗していたら、録画していない状態に戻して true を返す。</summary>
        public bool ClearFailedRecording(VideoRecorder failed)
        {
            if (!ReferenceEquals(_recorder, failed))
            {
                return false;
            }

            _recorder = null;
            return true;
        }

        /// <summary>録画を終える。保存した動画のパスを返す（保存できなければ null。理由はログに出る）。</summary>
        public async Task<string?> StopRecordingAsync()
        {
            if (_recorder is not { } recorder)
            {
                return null;
            }

            _recorder = null;
            return await recorder.StopAsync() ? recorder.FilePath : null;
        }

        /// <summary>動画の保存先（Capture 先の video フォルダー）。</summary>
        public string VideoDirectory => Path.Combine(OutputDirectory, "video");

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

            _lastFrameTick = Environment.TickCount64;
            lock (_frameLock)
            {
                _currentFrame?.Dispose();
                _currentFrame = frame.Clone();
                _frameNumber++;
            }

            GameScreen.Source = BitmapSourceConverter.ToBitmapSource(frame);
            CheckGameTitle(frame);
        }

        /// <summary>
        /// 一定間隔で、映っている画面（タイトル画面・HOME メニュー）のタイトルを判定する。
        /// 判定は別スレッドで行い、結果は UI スレッドで OnGameTitleDetected に渡す。
        /// </summary>
        private void CheckGameTitle(Mat frame)
        {
            if (_titleCheckRunning || DateTime.Now - _lastTitleCheck < TitleCheckInterval)
            {
                return;
            }

            if (!_titleDetectorLoaded)
            {
                _titleDetectorLoaded = true;
                try
                {
                    _titleDetector = GameTitleDetector.LoadDefault();
                    if (!_titleDetector.HasTemplates)
                    {
                        AppLog.Write("タイトル判定用の画像が無いため、タイトル判定は行いません。");
                    }
                }
                catch (Exception exception) when (exception is OpenCVException or IOException)
                {
                    AppLog.Write($"タイトル判定の準備に失敗しました: {exception.Message}");
                    _titleDetector = null;
                }
            }

            GameTitleDetector? detector = _titleDetector;
            if (detector is null || !detector.HasTemplates)
            {
                return;
            }

            _lastTitleCheck = DateTime.Now;
            _titleCheckRunning = true;
            Mat copy = frame.Clone();
            Task.Run(() =>
            {
                try
                {
                    return detector.Detect(copy);
                }
                finally
                {
                    copy.Dispose();
                }
            }).ContinueWith(task =>
            {
                _titleCheckRunning = false;
                if (task.IsFaulted)
                {
                    AppLog.Write($"タイトル判定でエラーが発生しました: {task.Exception?.GetBaseException().Message}");
                    return;
                }

                if (task.Result is not null && _isCapturing)
                {
                    OnGameTitleDetected(task.Result);
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void OnGameTitleDetected(GameTitleDetection detection)
        {
            string detectedId = detection.Profile.Id;
            if (!_reportedTitleIds.Add(detectedId))
            {
                return;
            }

            if (string.Equals(detectedId, Settings.GameTitleId, StringComparison.OrdinalIgnoreCase))
            {
                AppLog.Write($"映像のタイトルがプロジェクトと一致しました: {detection.Profile.DisplayName}（{detection.Source} {detection.Score:F2}）");
                return;
            }

            string message =
                $"映っている画面は「{detection.Profile.DisplayName}」のようです（{detection.Source}で判定）。\n" +
                $"このプロジェクトのゲームタイトルは「{Settings.GameTitle}」です。\n\n" +
                "コントローラーの割り当てがタイトルと合っていない可能性があります。ゲームソフトかプロジェクトを確認してください。";
            AppLog.Write($"警告: 映像のタイトル「{detection.Profile.DisplayName}」がプロジェクトのタイトル「{Settings.GameTitle}」と違います（{detection.Source} {detection.Score:F2}, {detection.TemplateFile}）");
            _controlWindow.ShowStatus($"警告: 映像は「{detection.Profile.DisplayName}」です（プロジェクトは「{Settings.GameTitle}」）");
            MessageBox.Show(this, message, "ゲームタイトルの確認", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void StopCapture()
        {
            bool wasCapturing = _capture is not null;
            _captureTimer.Stop();
            _isCapturing = false;
            _capture?.Release();
            _capture?.Dispose();
            _capture = null;
            if (_recorder is { } recorder)
            {
                _recorder = null;
                _ = recorder.StopAsync();
                AppLog.Write("キャプチャボードの接続を終えるので、録画を停止しました。");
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