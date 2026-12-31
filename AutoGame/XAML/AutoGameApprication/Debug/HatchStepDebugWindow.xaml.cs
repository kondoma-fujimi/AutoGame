using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using OpenCvSharp;
using Window = System.Windows.Window;

namespace AutoGameApprication
{
    /// <summary>
    /// Debug ビルド専用。
    /// ・「工程ごとの実行」タブ: 工程（親を手持ちに加える〜タマゴの補充）を選んで設定を入力し、
    ///   今の画面の判定を確かめたり、HatchStepRunner でその工程の操作と判定を実行したりする（HatchStepDebugWindow.Steps.cs）。
    /// ・「状態遷移」タブ: 自動孵化の状態遷移（HatchStateMachine）を、画面判定の結果を見ながら 1 ステップずつ動かす。
    ///   「判定だけ」ではコントローラーに何も送らない。操作を送るのは「ステップ実行」で押したときと「通常実行」のときだけ。
    /// </summary>
    public partial class HatchStepDebugWindow : Window
    {
        private const int MaxLogLines = 500;
        private static readonly Brush CurrentBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xE6, 0x80));
        private static readonly Brush DoneBrush = new SolidColorBrush(Color.FromRgb(0xE6, 0xF4, 0xEA));
        private static readonly Brush FaultBrush = new SolidColorBrush(Color.FromRgb(0xF8, 0xD7, 0xDA));

        private readonly MainWindow _mainWindow;
        private readonly Func<SwitchController?> _controllerAccessor;
        private readonly Func<bool> _isAutomationRunning;
        private readonly HatchStateMachine _machine = new();
        private readonly DispatcherTimer _loopTimer;
        private readonly Dictionary<GameState, Border> _flowBorders = new();
        private IVisionAnalyzer? _analyzer;
        private long _lastFrameNumber;
        private bool _analyzing;
        private bool _sending;
        private bool _closed;
        private CancellationTokenSource? _sendCancellation;
        private VisionResult? _latestResult;
        private HatchStep? _latestStep;

        public HatchStepDebugWindow(
            MainWindow mainWindow,
            Func<SwitchController?> controllerAccessor,
            Func<bool> isAutomationRunning,
            Action? eggSettingsChanged = null)
        {
            _mainWindow = mainWindow;
            _controllerAccessor = controllerAccessor;
            _isAutomationRunning = isAutomationRunning;
            _eggSettingsChanged = eggSettingsChanged;
            InitializeComponent();
            InitializeStepTab();

            _machine.CheckRecognitionTimeout = false;
            _loopTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _loopTimer.Tick += (_, _) => AnalyzeLatestFrame();

            BuildFlowPanel();
            StartStateComboBox.ItemsSource = HatchStateMachine.FlowStates;
            StartStateComboBox.SelectedItem = GameState.GetEggPower;
            UpdateModeButtons();
            UpdateStateDisplay();
            Closed += HatchStepDebugWindow_Closed;
        }

        private bool IsJudgeOnly => JudgeOnlyRadio.IsChecked == true;
        private bool IsStepMode => StepRadio.IsChecked == true;
        private bool IsAutoMode => AutoRadio.IsChecked == true;

        private void BuildFlowPanel()
        {
            for (int i = 0; i < HatchStateMachine.FlowStates.Count; i++)
            {
                GameState state = HatchStateMachine.FlowStates[i];
                if (i > 0)
                {
                    FlowPanel.Children.Add(new TextBlock { Text = "→", Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
                }

                var border = new Border
                {
                    BorderBrush = Brushes.Black,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 2, 0, 2),
                    Child = new TextBlock { Text = state.ToString() }
                };
                _flowBorders[state] = border;
                FlowPanel.Children.Add(border);
            }

            FlowPanel.Children.Add(new TextBlock { Text = "↺", Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        }

        private void ModeRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded)
            {
                return;
            }

            UpdateModeButtons();
            AddLog($"モードを「{((RadioButton)sender).Content}」にしました。");
            UpdateNextStepDisplay();
        }

        private void TimeoutCheck_Click(object sender, RoutedEventArgs e)
        {
            _machine.CheckRecognitionTimeout = TimeoutCheck.IsChecked == true;
        }

        private void ResetButton_Click(object sender, RoutedEventArgs e)
        {
            GameState start = StartStateComboBox.SelectedItem is GameState state ? state : GameState.GetEggPower;
            _machine.Reset(start);
            FaultText.Text = "";
            AddLog($"状態を {start} からやり直します。");
            UpdateStateDisplay();
            ReevaluateLatest();
        }

        private void LoopButton_Click(object sender, RoutedEventArgs e)
        {
            if (_loopTimer.IsEnabled)
            {
                StopLoop("判定を停止しました。");
                return;
            }

            if (!_mainWindow.IsCapturing)
            {
                MessageBox.Show(this, "映像がありません。ゲーム操作画面の「Capture board」でキャプチャボードに接続してください。", "孵化ステップ実行",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            EnsureAnalyzer();
            _loopTimer.Start();
            LoopButton.Content = "■ 停止";
            AddLog("判定を開始しました。");
            AnalyzeLatestFrame();
        }

        private void StepButton_Click(object sender, RoutedEventArgs e) => ApplyLatestStep(sendCommands: true);

        private void SkipButton_Click(object sender, RoutedEventArgs e) => ApplyLatestStep(sendCommands: false);

        private void StopLoop(string message)
        {
            _loopTimer.Stop();
            _sendCancellation?.Cancel();
            LoopButton.Content = "▶ 判定を開始";
            AddLog(message);
        }

        private void AnalyzeLatestFrame()
        {
            if (_analyzing || _closed || _analyzer is null)
            {
                return;
            }

            if (!_mainWindow.TryCopyLatestFrame(ref _lastFrameNumber, out Mat? frame) || frame is null)
            {
                if (!_mainWindow.IsCapturing)
                {
                    StopLoop("キャプチャボードの接続が切れたため、判定を停止しました。");
                }

                return;
            }

            _analyzing = true;
            IVisionAnalyzer analyzer = _analyzer;
            Task.Run(() =>
            {
                using var packet = new FramePacket(frame, DateTimeOffset.UtcNow);
                return analyzer.Analyze(packet, CancellationToken.None);
            }).ContinueWith(task =>
            {
                _analyzing = false;
                if (_closed)
                {
                    DisposeAnalyzer();
                    return;
                }

                if (task.IsFaulted)
                {
                    AddLog($"判定エラー: {task.Exception?.GetBaseException().Message}");
                    return;
                }

                OnVisionResult(ApplyOverrides(task.Result));
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private VisionResult ApplyOverrides(VisionResult result)
        {
            int eggCount = int.TryParse(OverrideEggCountTextBox.Text, out int count) && count >= 0 ? count : result.EggCount;
            return result with
            {
                HasEggPower = result.HasEggPower || OverrideEggPowerCheck.IsChecked == true,
                IsEggHatched = result.IsEggHatched || OverrideHatchedCheck.IsChecked == true,
                IsShinyCandidate = result.IsShinyCandidate || OverrideShinyCheck.IsChecked == true,
                EggCount = eggCount
            };
        }

        private void OnVisionResult(VisionResult result)
        {
            _latestResult = result;
            VisionText.Text =
                $"画面：{result.Screen}（{result.Confidence:F2}）" + (result.CursorIndex >= 0 ? $"　カーソル：{result.CursorIndex}" : "") + "\n" +
                $"IsPicnicOpen：{result.IsPicnicOpen}　IsBoxOpen：{result.IsBoxOpen}\n" +
                $"HasEggPower：{result.HasEggPower}　EggCount：{result.EggCount}\n" +
                $"IsEggHatched：{result.IsEggHatched}　IsShinyCandidate：{result.IsShinyCandidate}\n" +
                $"{DateTime.Now:HH:mm:ss}";

            ReevaluateLatest();

            // 「判定だけ」は操作を送らずに状態を進め、「通常実行」は操作を送って進める。
            // 「判定だけ」で同じ操作が毎回ログに出ないよう、状態が変わるとき（SetupParty の最初の操作を含む）だけ反映する。
            if (_latestStep is not { } step || _sending)
            {
                return;
            }

            bool changesState = step.Transitioned || step.InitialActionSent != _machine.InitialActionSent;
            if ((IsJudgeOnly && changesState) || (IsAutoMode && (changesState || step.Commands.Count > 0)))
            {
                ApplyLatestStep(sendCommands: IsAutoMode);
            }
        }

        /// <summary>最新の判定結果で、次に起きること（状態はまだ変えない）を求め直して表示する。</summary>
        private void ReevaluateLatest()
        {
            _latestStep = _latestResult is null ? null : _machine.Evaluate(_latestResult, DateTimeOffset.UtcNow);
            UpdateNextStepDisplay();
        }

        private void ApplyLatestStep(bool sendCommands)
        {
            if (_latestResult is null || _sending)
            {
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            HatchStep step = _machine.Evaluate(_latestResult, now);
            if (sendCommands && step.Commands.Count > 0 && !CanSendCommands(out string reason))
            {
                AddLog($"操作を送れません: {reason}");
                if (IsAutoMode)
                {
                    StopLoop("操作を送れないため、判定を停止しました。");
                }

                return;
            }

            _machine.Apply(step, _latestResult, now);
            LogStep(step, sendCommands);
            if (step.Fault is not null)
            {
                FaultText.Text = step.Fault;
                if (IsAutoMode)
                {
                    StopLoop("Faulted になったため、判定を停止しました。");
                }
            }

            if (sendCommands && step.Commands.Count > 0)
            {
                SendCommands(step.Commands);
            }

            UpdateStateDisplay();
            ReevaluateLatest();
        }

        private void LogStep(HatchStep step, bool sendCommands)
        {
            foreach (IControllerCommand command in step.Commands)
            {
                AddLog(sendCommands ? $"[Cmd] {command} を送信" : $"[Cmd] {command}（送らない）");
            }

            if (step.Fault is { } fault)
            {
                AddLog($"[State] {step.From} -> Faulted: {fault}");
            }
            else if (step.From != step.To)
            {
                AddLog($"[State] {step.From} -> {step.To}");
            }
        }

        private bool CanSendCommands(out string reason)
        {
            if (_isAutomationRunning())
            {
                reason = "AUTO（自動孵化）の実行中です。AUTOを止めてから使ってください。";
                return false;
            }

            if (_controllerAccessor() is null)
            {
                reason = "コントローラーが未接続です。ゲーム操作画面の「Pad」で接続してください。";
                return false;
            }

            reason = "";
            return true;
        }

        private void SendCommands(IReadOnlyList<IControllerCommand> commands)
        {
            if (_controllerAccessor() is not SwitchController controller)
            {
                return;
            }

            _sending = true;
            UpdateModeButtons();
            var cancellation = new CancellationTokenSource();
            _sendCancellation = cancellation;
            Task.Run(() =>
            {
                controller.EnterAutomaticMode();
                try
                {
                    foreach (IControllerCommand command in commands)
                    {
                        command.Execute(controller, cancellation.Token);
                    }
                }
                finally
                {
                    try
                    {
                        controller.ReleaseAutomaticInputs();
                    }
                    finally
                    {
                        controller.ExitAutomaticMode();
                    }
                }
            }).ContinueWith(task =>
            {
                _sending = false;
                cancellation.Dispose();
                if (ReferenceEquals(_sendCancellation, cancellation))
                {
                    _sendCancellation = null;
                }

                if (_closed)
                {
                    return;
                }

                if (task.IsFaulted && task.Exception?.GetBaseException() is not OperationCanceledException)
                {
                    AddLog($"操作の送信でエラー: {task.Exception?.GetBaseException().Message}");
                }

                UpdateModeButtons();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void UpdateModeButtons()
        {
            StepButton.IsEnabled = IsStepMode && !_sending;
            SkipButton.IsEnabled = IsStepMode && !_sending;
        }

        private void UpdateStateDisplay()
        {
            GameState current = _machine.State;
            int currentIndex = IndexOf(current);
            foreach ((GameState state, Border border) in _flowBorders)
            {
                bool isCurrent = state == current;
                border.Background = isCurrent ? CurrentBrush : IndexOf(state) < currentIndex ? DoneBrush : Brushes.White;
                border.BorderThickness = new Thickness(isCurrent ? 2 : 1);
                ((TextBlock)border.Child).FontWeight = isCurrent ? FontWeights.Bold : FontWeights.Normal;
            }

            if (current == GameState.Faulted)
            {
                foreach (Border border in _flowBorders.Values)
                {
                    border.Background = FaultBrush;
                }
            }

            ControllerText.Text = $"現在の状態：{current}";
        }

        private static int IndexOf(GameState state)
        {
            for (int i = 0; i < HatchStateMachine.FlowStates.Count; i++)
            {
                if (HatchStateMachine.FlowStates[i] == state)
                {
                    return i;
                }
            }

            return -1;
        }

        private void UpdateNextStepDisplay()
        {
            if (_latestStep is not { } step)
            {
                NextCommandText.Text = "（まだ判定していません）";
                NextTransitionText.Text = "";
                return;
            }

            NextCommandText.Text = step.Commands.Count == 0
                ? "（なし）"
                : string.Join("\n", step.Commands.Select(command => command.ToString()));
            NextTransitionText.Text = step.Fault is { } fault
                ? $"次：Faulted（{fault}）"
                : step.From != step.To
                    ? $"次の状態：{step.From} → {step.To}"
                    : $"状態はそのまま（{step.From}）";
            if (IsJudgeOnly && step.Commands.Count > 0)
            {
                NextTransitionText.Text += "\n※「判定だけ」なので操作は送りません";
            }
        }

        private void EnsureAnalyzer()
        {
            if (_analyzer is not null)
            {
                return;
            }

            TemplateVisionAnalyzer? templateAnalyzer = TemplateVisionAnalyzer.TryLoadDefault(out string? error);
            if (templateAnalyzer is null)
            {
                AddLog($"画面判定テンプレートを読み込めませんでした（{error}）。画面はすべて Unknown になります。");
                _analyzer = new OpenCvVisionAnalyzer();
            }
            else
            {
                _analyzer = templateAnalyzer;
            }
        }

        private void DisposeAnalyzer()
        {
            (_analyzer as IDisposable)?.Dispose();
            _analyzer = null;
        }

        private void AddLog(string message)
        {
            DebugLogList.Items.Add($"{DateTime.Now:HH:mm:ss.fff} {message}");
            while (DebugLogList.Items.Count > MaxLogLines)
            {
                DebugLogList.Items.RemoveAt(0);
            }

            DebugLogList.ScrollIntoView(DebugLogList.Items[^1]);
            AppLog.Write($"孵化ステップ実行: {message}");
        }

        private void HatchStepDebugWindow_Closed(object? sender, EventArgs e)
        {
            _closed = true;
            CloseStepTab();
            _loopTimer.Stop();
            _sendCancellation?.Cancel();
            if (!_analyzing)
            {
                DisposeAnalyzer();
            }
        }
    }
}
