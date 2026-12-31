using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using Microsoft.Win32;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using Point = OpenCvSharp.Point;
using Rect = OpenCvSharp.Rect;
using Size = OpenCvSharp.Size;
using Window = System.Windows.Window;

namespace AutoGameApprication
{
    /// <summary>
    /// Debug ビルド専用。ライブ映像か保存画像に対して、画面判定・ゲームタイトル判定を好きなときに実行し、
    /// 一致度と判定枠を表示する。コントローラーには何も送らない。
    /// </summary>
    public partial class VisionDebugWindow : Window
    {
        private const int MaxLogLines = 500;
        private static readonly Size DefaultBaseSize = new(1280, 720);
        private static readonly Brush MatchBrush = new SolidColorBrush(Color.FromRgb(0x2D, 0x9C, 0x4A));
        private static readonly Brush NoMatchBrush = Brushes.Gray;

        private readonly MainWindow _mainWindow;
        private readonly DispatcherTimer _continuousTimer;
        private TemplateVisionAnalyzer? _analyzer;
        private GameTitleDetector? _titleDetector;
        private bool _analyzersLoaded;
        private bool _running;
        private bool _closed;
        private Mat? _fileImage;
        private AnalysisResult? _lastResult;

        public VisionDebugWindow(MainWindow mainWindow)
        {
            _mainWindow = mainWindow;
            InitializeComponent();
            _continuousTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _continuousTimer.Tick += (_, _) => RunAnalysis();
            Closed += VisionDebugWindow_Closed;
        }

        private void RunOnceButton_Click(object sender, RoutedEventArgs e) => RunAnalysis();

        private void ContinuousButton_Checked(object sender, RoutedEventArgs e)
        {
            ContinuousButton.Content = "■ 連続実行を止める";
            _continuousTimer.Start();
            RunAnalysis();
        }

        private void ContinuousButton_Unchecked(object sender, RoutedEventArgs e)
        {
            ContinuousButton.Content = "連続実行（1秒ごと）";
            _continuousTimer.Stop();
        }

        private void OpenImageButton_Click(object sender, RoutedEventArgs e)
        {
            string imageDirectory = Path.Combine(_mainWindow.OutputDirectory, "image");
            var dialog = new OpenFileDialog
            {
                Title = "解析する画像を開く",
                Filter = "画像ファイル (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|すべてのファイル (*.*)|*.*",
                InitialDirectory = Directory.Exists(imageDirectory) ? imageDirectory : _mainWindow.OutputDirectory,
                CheckFileExists = true
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            Mat image = Cv2.ImRead(dialog.FileName, ImreadModes.Color);
            if (image.Empty())
            {
                image.Dispose();
                MessageBox.Show(this, $"画像を読み込めませんでした。\n{dialog.FileName}", "画像を開く", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            _fileImage?.Dispose();
            _fileImage = image;
            FilePathText.Text = dialog.FileName;
            // 黒い画面の上なので、テーマの明るい文字色（Themes/DexTheme.xaml）にする
            FilePathText.Foreground = (Brush)FindResource("DexScreenTextBrush");
            FileRadio.IsChecked = true;
            RunAnalysis();
        }

        private void SaveImageButton_Click(object sender, RoutedEventArgs e)
        {
            if (_lastResult is null)
            {
                MessageBox.Show(this, "先に解析を実行してください。", "画像を保存", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                string directory = Path.Combine(_mainWindow.OutputDirectory, "image");
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, $"debug_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                if (!Cv2.ImWrite(path, _lastResult.Frame))
                {
                    throw new IOException($"画像を保存できませんでした: {path}");
                }

                AddLog($"画像を保存しました: {path}");
                AppLog.Write($"AI解析デバッグ: 画像を保存しました: {path}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OpenCVException)
            {
                MessageBox.Show(this, exception.Message, "画像を保存", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ReloadButton_Click(object sender, RoutedEventArgs e)
        {
            if (_running)
            {
                AddLog("解析中のため、終わってからもう一度押してください。");
                return;
            }

            DisposeAnalyzers();
            _analyzersLoaded = false;
            EnsureAnalyzers();
            AddLog("テンプレートを読み込み直しました。");
        }

        private void DisplayOption_Click(object sender, RoutedEventArgs e)
        {
            if (_lastResult is not null)
            {
                ShowResult(_lastResult, addLog: false);
            }
        }

        private void RunAnalysis()
        {
            if (_running || _closed)
            {
                return;
            }

            Mat? frame = GetInputFrame(out string? error);
            if (frame is null)
            {
                PreviewInfoText.Text = error;
                return;
            }

            EnsureAnalyzers();
            bool doScreen = ScreenCheck.IsChecked == true;
            bool doTitle = TitleCheck.IsChecked == true;
            if (!doScreen && !doTitle)
            {
                frame.Dispose();
                PreviewInfoText.Text = "実行する解析を選んでください";
                return;
            }

            TemplateVisionAnalyzer? analyzer = doScreen ? _analyzer : null;
            GameTitleDetector? detector = doTitle ? _titleDetector : null;
            string source = LiveRadio.IsChecked == true ? "ライブ" : "保存画像";
            _running = true;
            RunOnceButton.IsEnabled = false;

            Task.Run(() => Analyze(frame, analyzer, detector, source))
                .ContinueWith(task =>
                {
                    _running = false;
                    RunOnceButton.IsEnabled = true;
                    if (_closed)
                    {
                        if (task.IsCompletedSuccessfully)
                        {
                            task.Result.Dispose();
                        }

                        DisposeAnalyzers();
                        return;
                    }

                    if (task.IsFaulted)
                    {
                        string message = task.Exception?.GetBaseException().Message ?? "不明なエラー";
                        AddLog($"エラー: {message}");
                        AppLog.Write($"AI解析デバッグでエラーが発生しました: {message}");
                        return;
                    }

                    _lastResult?.Dispose();
                    _lastResult = task.Result;
                    ShowResult(task.Result, addLog: true);
                }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private Mat? GetInputFrame(out string? error)
        {
            error = null;
            if (FileRadio.IsChecked == true)
            {
                if (_fileImage is null)
                {
                    error = "「画像を開く...」で解析する画像を選んでください";
                    return null;
                }

                return _fileImage.Clone();
            }

            long frameNumber = -1;
            if (!_mainWindow.TryCopyLatestFrame(ref frameNumber, out Mat? frame) || frame is null)
            {
                error = "映像がありません。ゲーム操作画面の「Capture board」でキャプチャボードに接続してください";
                return null;
            }

            return frame;
        }

        private static AnalysisResult Analyze(Mat frame, TemplateVisionAnalyzer? analyzer, GameTitleDetector? detector, string source)
        {
            try
            {
                var stopwatch = Stopwatch.StartNew();
                ScreenClassification? classification = analyzer?.Classify(frame);
                IReadOnlyList<GameTitleScore> titleScores = detector?.ScoreAll(frame) ?? Array.Empty<GameTitleScore>();
                GameTitleDetection? title = detector?.Detect(frame);
                stopwatch.Stop();
                return new AnalysisResult(frame, source, classification, detector is not null, titleScores, title, stopwatch.ElapsedMilliseconds);
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }

        private void ShowResult(AnalysisResult result, bool addLog)
        {
            using (Mat display = DrawOverlay(result))
            {
                PreviewImage.Source = BitmapSourceConverter.ToBitmapSource(display);
            }

            PreviewInfoText.Text = $"{result.Source} {result.Frame.Width}x{result.Frame.Height} / 解析 {result.ElapsedMilliseconds}ms / {DateTime.Now:HH:mm:ss}";

            var rows = new List<ScoreRow>();
            if (result.Classification is { } classification)
            {
                rows.AddRange(classification.Scores.Select(score => new ScoreRow(
                    "画面", score.Screen.ToString(), score.Score, score.Threshold, score.IsMatch, score.TemplateFile)));
            }

            rows.AddRange(result.TitleScores.Select(score => new ScoreRow(
                "タイトル", score.Profile.DisplayName, score.Score, score.Threshold, score.IsMatch, $"{score.Source}: {score.TemplateFile}")));
            ScoreList.ItemsSource = rows;

            ResultText.Text = DescribeResult(result);
            if (addLog)
            {
                AddLog(DescribeForLog(result));
            }
        }

        private string DescribeResult(AnalysisResult result)
        {
            var builder = new StringBuilder();
            if (result.Classification is { } classification)
            {
                builder.AppendLine(classification.Screen == GameScreen.Unknown
                    ? "画面判定：Unknown（どの画面もしきい値未満）"
                    : $"画面判定：{classification.Screen}（{classification.Confidence:F2}）");
                if (classification.CursorIndex >= 0)
                {
                    builder.AppendLine($"カーソル：{classification.CursorIndex}番目（0始まり）");
                }
                else if (FindCursorDefinition(classification.Screen) is not null)
                {
                    builder.AppendLine("カーソル：見つかりません");
                }
            }
            else if (ScreenCheck.IsChecked == true)
            {
                builder.AppendLine("画面判定：テンプレートを読み込めていません（ログを確認してください）");
            }

            if (result.TitleChecked)
            {
                if (_titleDetector is null || !_titleDetector.HasTemplates)
                {
                    builder.AppendLine("タイトル判定：判定用の画像がありません");
                }
                else
                {
                    builder.AppendLine(result.Title is { } title
                        ? $"タイトル判定：{title.Profile.DisplayName}（{title.Source} {title.Score:F2}）"
                        : "タイトル判定：判定なし（タイトル画面かHOMEメニューのときだけ判定できます）");
                }
            }

            return builder.ToString().TrimEnd();
        }

        private static string DescribeForLog(AnalysisResult result)
        {
            var parts = new List<string>();
            if (result.Classification is { } classification)
            {
                parts.Add($"[画面判定] {classification.Describe()}");
            }

            if (result.TitleChecked)
            {
                parts.Add(result.Title is { } title
                    ? $"[タイトル] {title.Profile.DisplayName} ({title.Source} {title.Score:F2})"
                    : "[タイトル] なし");
            }

            return $"{DateTime.Now:HH:mm:ss.fff} {result.Source} {string.Join(" ", parts)} ({result.ElapsedMilliseconds}ms)";
        }

        /// <summary>基準解像度（1280x720）に合わせた画像に、判定枠を描く。</summary>
        private Mat DrawOverlay(AnalysisResult result)
        {
            Size baseSize = _analyzer?.Catalog.BaseSize ?? DefaultBaseSize;
            var display = new Mat();
            Cv2.Resize(result.Frame, display, baseSize, 0, 0, InterpolationFlags.Area);
            if (OverlayCheck.IsChecked != true || result.Classification is not { } classification)
            {
                return display;
            }

            bool showBelowThreshold = ShowBelowThresholdCheck.IsChecked == true;
            var green = new Scalar(60, 220, 60);
            var red = new Scalar(80, 80, 255);
            var yellow = new Scalar(0, 216, 255);

            foreach (ScreenScore score in classification.Scores)
            {
                if (score.MatchRect is not { } rect || (!score.IsMatch && !showBelowThreshold))
                {
                    continue;
                }

                Scalar color = score.IsMatch ? green : red;
                Cv2.Rectangle(display, rect, color, 2);
                Cv2.PutText(display, $"{score.Screen} {score.Score:F2}", new Point(rect.X, Math.Max(14, rect.Y - 6)),
                    HersheyFonts.HersheySimplex, 0.5, color, 1, LineTypes.AntiAlias);
            }

            if (FindCursorDefinition(classification.Screen) is { } cursor)
            {
                Cv2.Rectangle(display, cursor.Rect, yellow, 2);
                if (classification.CursorIndex >= 0)
                {
                    int centerY = (int)Math.Round(cursor.FirstCenterY + classification.CursorIndex * cursor.Pitch);
                    int halfPitch = (int)Math.Round(cursor.Pitch / 2);
                    var row = new Rect(cursor.X, centerY - halfPitch, cursor.Width, halfPitch * 2);
                    using Mat overlay = display.Clone();
                    Cv2.Rectangle(overlay, row, yellow, -1);
                    Cv2.AddWeighted(overlay, 0.3, display, 0.7, 0, display);
                    Cv2.Rectangle(display, row, yellow, 2);
                    Cv2.PutText(display, $"cursor={classification.CursorIndex}", new Point(row.X + 4, row.Y + 16),
                        HersheyFonts.HersheySimplex, 0.5, yellow, 1, LineTypes.AntiAlias);
                }
            }

            return display;
        }

        private CursorDefinition? FindCursorDefinition(GameScreen screen)
        {
            return _analyzer?.Catalog.Screens
                .FirstOrDefault(loaded => loaded.Definition.Screen == screen)?
                .Definition.Cursor;
        }

        private void EnsureAnalyzers()
        {
            if (_analyzersLoaded)
            {
                return;
            }

            _analyzersLoaded = true;
            _analyzer = TemplateVisionAnalyzer.TryLoadDefault(out string? error);
            if (_analyzer is null)
            {
                AddLog($"画面判定テンプレートを読み込めませんでした: {error}");
            }

            try
            {
                _titleDetector = GameTitleDetector.LoadDefault();
                if (!_titleDetector.HasTemplates)
                {
                    AddLog("タイトル判定用の画像がありません。");
                }
            }
            catch (Exception exception) when (exception is OpenCVException or IOException)
            {
                AddLog($"タイトル判定の準備に失敗しました: {exception.Message}");
                _titleDetector = null;
            }
        }

        private void DisposeAnalyzers()
        {
            _analyzer?.Dispose();
            _analyzer = null;
            _titleDetector?.Dispose();
            _titleDetector = null;
        }

        private void AddLog(string message)
        {
            DebugLogList.Items.Add(message);
            while (DebugLogList.Items.Count > MaxLogLines)
            {
                DebugLogList.Items.RemoveAt(0);
            }

            DebugLogList.ScrollIntoView(DebugLogList.Items[^1]);
        }

        private void VisionDebugWindow_Closed(object? sender, EventArgs e)
        {
            _closed = true;
            _continuousTimer.Stop();
            _fileImage?.Dispose();
            _fileImage = null;
            _lastResult?.Dispose();
            _lastResult = null;
            // 解析中なら、終わったときに解放する（RunAnalysis の ContinueWith）。
            if (!_running)
            {
                DisposeAnalyzers();
            }
        }

        private sealed record AnalysisResult(
            Mat Frame,
            string Source,
            ScreenClassification? Classification,
            bool TitleChecked,
            IReadOnlyList<GameTitleScore> TitleScores,
            GameTitleDetection? Title,
            long ElapsedMilliseconds) : IDisposable
        {
            public void Dispose() => Frame.Dispose();
        }

        private sealed record ScoreRow(string Kind, string Name, double Score, double Threshold, bool IsMatch, string Detail)
        {
            public string ScoreText => Score.ToString("F2");
            public string ThresholdText => Threshold.ToString("F2");
            public string ResultText => IsMatch ? "OK" : "-";
            public Brush BarBrush => IsMatch ? MatchBrush : NoMatchBrush;
        }
    }
}
