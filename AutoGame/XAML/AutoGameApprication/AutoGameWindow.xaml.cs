using System.Windows;
using System.Windows.Threading;
using AutoGameApprication.Automation;

namespace AutoGameApprication
{
    public partial class AutoGameWindow : Window
    {
        private readonly MainWindow _mainWindow;
        private readonly Func<SwitchController?> _controllerAccessor;
        private readonly Action _stopCapture;
        private readonly DispatcherTimer _statusTimer;
        private AutomationRuntime? _runtime;

        public bool IsRunning => _runtime?.IsRunning == true;

        public AutoGameWindow(
            MainWindow mainWindow,
            Func<SwitchController?> controllerAccessor,
            Action stopCapture)
        {
            _mainWindow = mainWindow;
            _controllerAccessor = controllerAccessor;
            _stopCapture = stopCapture;
            InitializeComponent();
            _statusTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            _statusTimer.Tick += (_, _) => UpdateStatus();
            Closed += (_, _) => StopAutomation();
        }

        private void StartButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_controllerAccessor() is not SwitchController controller)
                {
                    throw new InvalidOperationException("先にManualコントローラーを接続してください。");
                }

                _stopCapture();
                var source = new OpenCvCaptureSource(_mainWindow.Settings.CaptureDeviceIndex);
                _runtime = new AutomationRuntime(source, controller);
                _runtime.Start();
                _statusTimer.Start();
                UpdateStatus();
                AppLog.Write("自動孵化を開始しました。");
            }
            catch (Exception exception)
            {
                _runtime?.Dispose();
                _runtime = null;
                StatusText.Text = $"開始エラー: {exception.Message}";
                AppLog.Write($"自動孵化開始エラー: {exception.Message}");
            }
        }

        private void EndButton_Click(object sender, RoutedEventArgs e)
        {
            StopAutomation();
        }

        public void StopAutomation()
        {
            _statusTimer.Stop();
            _runtime?.Dispose();
            _runtime = null;
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            if (_runtime is null)
            {
                StatusText.Text = "停止中";
                return;
            }

            GameStateSnapshot snapshot = _runtime.SharedState.Snapshot;
            StatusText.Text = snapshot.Error is null
                ? snapshot.State.ToString()
                : $"{snapshot.State}: {snapshot.Error}";
            CurrentCountTextBox.Text = snapshot.Vision.EggCount.ToString();
        }
    }
}