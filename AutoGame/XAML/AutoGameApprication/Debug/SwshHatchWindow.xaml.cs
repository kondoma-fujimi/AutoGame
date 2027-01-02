using System.IO;
using System.Windows;
using AutoGameApprication.EggHatching;
using AutoGameApprication.Navigation;
using AutoGameApprication.SwshHatching;
using Microsoft.Win32;
using OpenCvSharp;
using Window = System.Windows.Window;

namespace AutoGameApprication
{
    /// <summary>
    /// Debug ビルド専用。ソード・シールドの孵化（自転車でぐるぐる → 「おや…？」 → 「うまれた」）を動かす画面。
    /// 手順は SwshHatchRunner、ゲームとのやりとりは SwshHatchGame にある。ここは入力と表示だけ。
    /// </summary>
    public partial class SwshHatchWindow : Window
    {
        private const int MaxLogLines = 500;

        private readonly MainWindow _mainWindow;
        private readonly Func<SwitchController?> _controllerAccessor;
        private readonly Func<bool> _isAutomationRunning;
        private CancellationTokenSource? _cancellation;
        private bool _closed;

        public SwshHatchWindow(MainWindow mainWindow, Func<SwitchController?> controllerAccessor, Func<bool> isAutomationRunning)
        {
            _mainWindow = mainWindow;
            _controllerAccessor = controllerAccessor;
            _isAutomationRunning = isAutomationRunning;
            InitializeComponent();
            EggCountComboBox.ItemsSource = Enumerable.Range(1, 6);
            EggCountComboBox.SelectedIndex = 0;
            Closed += (_, _) =>
            {
                _closed = true;
                _cancellation?.Cancel();
            };
        }

        // ------------------------------------------------------------------
        // 孵化
        // ------------------------------------------------------------------

        private async void StartButton_Click(object sender, RoutedEventArgs e)
        {
            if (_cancellation is not null || !TryReadOptions(out SwshHatchOptions options) || !CanStart(out SwitchController? controller))
            {
                return;
            }

            var game = new SwshHatchGame(controller, _mainWindow.TryCopyLatestFrame, WindowsOcrLabelReader.Shared,
                dialog => Post(() => ShowReadText(dialog)));
            var runner = new SwshHatchRunner(game, options, message => Post(() => AddLog(message)));
            runner.Progress += (phase, hatched) =>
            {
                Post(() => StatusText.Text = $"{Describe(phase)}　孵った数 {hatched} / {options.EggCount}");
                if (phase is SwshHatchPhase.Hatching or SwshHatchPhase.Born)
                {
                    // 資料や見本に使えるよう、「おや…？」と「うまれた」の画面を残す。
                    SaveFrame(phase == SwshHatchPhase.Hatching ? "oya" : "born");
                }
            };

            using var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            SetRunning(true);
            string result;
            try
            {
                await Task.Run(() => NavigationRunner.RunWithAutomaticMode(controller, () => runner.Run(cancellation.Token)));
                result = $"完了　孵った数 {runner.Hatched} / {options.EggCount}";
            }
            catch (OperationCanceledException)
            {
                result = $"停止しました　孵った数 {runner.Hatched} / {options.EggCount}";
            }
            catch (Exception exception)
            {
                SaveFrame("stopped");
                result = $"止まりました　孵った数 {runner.Hatched} / {options.EggCount}";
                AddLog(exception.Message);
            }
            finally
            {
                _cancellation = null;
            }

            if (_closed)
            {
                return;
            }

            SetRunning(false);
            StatusText.Text = result;
            AddLog(result);
        }

        private void StopButton_Click(object sender, RoutedEventArgs e) => _cancellation?.Cancel();

        private bool TryReadOptions(out SwshHatchOptions options)
        {
            options = new SwshHatchOptions();
            if (!TryReadNumber(CircleStepBox.Text, 50, 2000, out int circle) ||
                !TryReadNumber(DashSecondsBox.Text, 0, 60, out int dash) ||
                !TryReadNumber(RideMinutesBox.Text, 1, 120, out int minutes))
            {
                StatusText.Text = "数字を見直してください（円 50〜2000、Bダッシュ 0〜60、上限 1〜120）";
                return false;
            }

            options = options with
            {
                EggCount = (int)EggCountComboBox.SelectedItem,
                CircleStep = TimeSpan.FromMilliseconds(circle),
                DashInterval = TimeSpan.FromSeconds(dash),
                RideTimeout = TimeSpan.FromMinutes(minutes)
            };
            return true;
        }

        private static bool TryReadNumber(string text, int min, int max, out int value) =>
            int.TryParse(text.Trim(), out value) && value >= min && value <= max;

        private bool CanStart([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SwitchController? controller)
        {
            controller = _controllerAccessor();
            string? problem =
                _isAutomationRunning() ? "AUTO の実行中です。止めてから使ってください。" :
                controller is null ? "コントローラーが未接続です。ゲーム操作画面の「Pad」で接続してください。" :
                controller.IsAutomaticMode ? "ほかの画面が自動操作中です。止めてから使ってください。" :
                !_mainWindow.IsCapturing ? "映像がありません。ゲーム操作画面の「Capture board」で接続してください。" :
                OcrProblem();
            if (problem is null && controller is not null)
            {
                return true;
            }

            StatusText.Text = problem;
            return false;
        }

        private static string? OcrProblem() => WindowsOcrLabelReader.Shared.IsAvailable
            ? null
            : "文字認識が使えません。Windows の設定 → 時刻と言語 → 言語 → 日本語 → オプション で「光学式文字認識」を入れてください。";

        private static string Describe(SwshHatchPhase phase) => phase switch
        {
            SwshHatchPhase.Riding => "ぐるぐる走っています",
            SwshHatchPhase.Hatching => "「おや…？」 演出を待っています",
            _ => "うまれた！"
        };

        // ------------------------------------------------------------------
        // 文字を読んでみるだけ（ボタンは押さない）
        // ------------------------------------------------------------------

        private async void ReadNowButton_Click(object sender, RoutedEventArgs e)
        {
            long frameNumber = 0;
            if (!_mainWindow.IsCapturing || !_mainWindow.TryCopyLatestFrame(ref frameNumber, out Mat? frame) || frame is null)
            {
                StatusText.Text = "映像がありません。ゲーム操作画面の「Capture board」で接続してください。";
                return;
            }

            await ReadOnce(frame, "今の画面");
        }

        private async void ReadImageButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Filter = "画像|*.png;*.jpg;*.jpeg", Title = "「おや…？」や「うまれた」のスクショを選ぶ" };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            // 日本語のファイル名でも開けるよう、中身を読んでから画像にする。
            Mat image = Cv2.ImDecode(await File.ReadAllBytesAsync(dialog.FileName), ImreadModes.Color);
            if (image.Empty())
            {
                image.Dispose();
                StatusText.Text = "画像を開けませんでした。";
                return;
            }

            await ReadOnce(image, Path.GetFileName(dialog.FileName));
        }

        private async Task ReadOnce(Mat image, string name)
        {
            using (image)
            {
                if (OcrProblem() is { } problem)
                {
                    StatusText.Text = problem;
                    return;
                }

                try
                {
                    SwshDialog dialog = await Task.Run(() => SwshDialogReader.Read(WindowsOcrLabelReader.Shared, image));
                    string text = dialog.Text;
                    string kind = SwshHatchRunner.Classify(text) switch
                    {
                        SwshDialogKind.Oya => "「おや…？」と判定",
                        SwshDialogKind.Born => "「うまれた」と判定",
                        _ => "孵化の会話ではないと判定"
                    };
                    ShowReadText(dialog);
                    StatusText.Text = kind;
                    AddLog($"{name}: {kind}（読めた文字: {(text.Length == 0 ? "なし" : text)}、会話の窓: {(dialog.WindowOpen ? "あり" : "なし")}）");
                }
                catch (Exception exception)
                {
                    StatusText.Text = "文字を読めませんでした。";
                    AddLog(exception.Message);
                }
            }
        }

        // ------------------------------------------------------------------
        // 表示
        // ------------------------------------------------------------------

        /// <summary>今の画面を、状態の画像と同じフォルダー（ドキュメント\AutoGame\Status\images）に残す。失敗しても続ける。</summary>
        private void SaveFrame(string label)
        {
            try
            {
                long frameNumber = 0;
                if (!_mainWindow.TryCopyLatestFrame(ref frameNumber, out Mat? frame) || frame is null)
                {
                    return;
                }

                using (frame)
                {
                    Directory.CreateDirectory(HatchStatusReporter.ImageFolder);
                    string path = Path.Combine(HatchStatusReporter.ImageFolder, $"swsh_{DateTime.Now:yyyyMMdd_HHmmss}_{label}.png");
                    File.WriteAllBytes(path, frame.ImEncode(".png"));
                    Post(() => AddLog($"画面を保存しました: {path}"));
                }
            }
            catch (Exception exception)
            {
                Post(() => AddLog($"画面を保存できませんでした（{exception.Message}）。"));
            }
        }

        private void Post(Action action) => Dispatcher.BeginInvoke(() =>
        {
            if (!_closed)
            {
                action();
            }
        });

        private void SetRunning(bool running)
        {
            StartButton.IsEnabled = !running;
            ReadNowButton.IsEnabled = !running;
            ReadImageButton.IsEnabled = !running;
            StopButton.IsEnabled = running;
        }

        private void ShowReadText(SwshDialog dialog) =>
            ReadText.Text = $"読めた文字: {(dialog.Text.Length == 0 ? "（なし）" : dialog.Text)}　会話の窓: {(dialog.WindowOpen ? "あり" : "なし")}";

        private void AddLog(string message)
        {
            AppLog.Write($"[剣盾の孵化] {message}");
            LogListBox.Items.Add($"{DateTime.Now:HH:mm:ss} {message}");
            while (LogListBox.Items.Count > MaxLogLines)
            {
                LogListBox.Items.RemoveAt(0);
            }

            LogListBox.ScrollIntoView(LogListBox.Items[^1]);
        }
    }
}
