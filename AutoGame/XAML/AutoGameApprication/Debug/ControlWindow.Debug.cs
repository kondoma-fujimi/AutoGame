using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AutoGameApprication
{
    // Debug ビルドのときだけコンパイルされる（csproj で Release から除外）。
    // ゲーム操作画面に「Debug」メニューを追加し、ログ画面・AI解析デバッグ・孵化ステップ実行・画面と操作の記録を開けるようにする。
    public partial class ControlWindow
    {
        private MapBuildDebugWindow? _mapBuildDebugWindow;
        private LogWindow? _logWindow;
        private VisionDebugWindow? _visionDebugWindow;
        private HatchStepDebugWindow? _hatchStepDebugWindow;
        private GameplayRecorderWindow? _gameplayRecorderWindow;
        private SwshHatchWindow? _swshHatchWindow;

        partial void InitializeDebugFeatures()
        {
            var debugMenu = new MenuItem
            {
                Header = "Debug",
                // 黒い画面の上でも読めるように、テーマのピンク寄りの赤（Themes/DexTheme.xaml）を使う
                Foreground = (Brush)FindResource("DexErrorOnScreenBrush"),
                ToolTip = "Debugビルドのときだけ表示されるメニューです"
            };
            debugMenu.Items.Add(CreateMenuItem("ログ出力...", ShowLogWindow));
            debugMenu.Items.Add(new Separator());
            debugMenu.Items.Add(CreateMenuItem("AI解析デバッグ...", ShowVisionDebugWindow));
            debugMenu.Items.Add(CreateMenuItem("地図作成（手動・8 方向に 1 回ずつ）...", ShowMapBuildDebugWindow));
            debugMenu.Items.Add(CreateMenuItem("孵化ステップ実行...", ShowHatchStepDebugWindow));
            debugMenu.Items.Add(CreateMenuItem("剣盾の孵化...", ShowSwshHatchWindow));
            debugMenu.Items.Add(new Separator());
            debugMenu.Items.Add(CreateMenuItem("画面と操作の記録（AI学習用）...", ShowGameplayRecorderWindow));
            MainMenu.Items.Add(debugMenu);
            Title += "  [DEBUG]";
        }

        partial void CloseDebugWindows()
        {
            _gameplayRecorderWindow?.Close();
            _swshHatchWindow?.Close();
            _hatchStepDebugWindow?.Close();
            _visionDebugWindow?.Close();
            _mapBuildDebugWindow?.Close();
        }

        private static MenuItem CreateMenuItem(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            return item;
        }

        internal void ShowLogWindow()
        {
            if (_logWindow is null)
            {
                // ログの場所を空けるため、開いた時と閉じた時にゲーム画面の高さを変える。
                _logWindow = CreateOwnedWindow(new LogWindow(), () =>
                {
                    _logWindow = null;
                    Layout.WindowArranger.Arrange(_mainWindow);
                });
                Layout.WindowArranger.Arrange(_logWindow);
                ShowOrActivate(_logWindow);
                Layout.WindowArranger.Arrange(_mainWindow);
                return;
            }

            ShowOrActivate(_logWindow);
        }

        private void ShowVisionDebugWindow()
        {
            _visionDebugWindow ??= CreateOwnedWindow(new VisionDebugWindow(_mainWindow), () => _visionDebugWindow = null);
            ShowOrActivate(_visionDebugWindow);
        }

        private void ShowMapBuildDebugWindow()
        {
            _mapBuildDebugWindow ??= CreateOwnedWindow(
                new MapBuildDebugWindow(_mainWindow, () => ManualController, () => IsAutomationRunning),
                () => _mapBuildDebugWindow = null);
            ShowOrActivate(_mapBuildDebugWindow);
        }

        private void ShowHatchStepDebugWindow()
        {
            _hatchStepDebugWindow ??= CreateOwnedWindow(
                new HatchStepDebugWindow(_mainWindow, () => ManualController, () => IsAutomationRunning, () => _autoGameWindow?.LoadFromSettings()),
                () => _hatchStepDebugWindow = null);
            ShowOrActivate(_hatchStepDebugWindow);
        }

        private void ShowSwshHatchWindow()
        {
            _swshHatchWindow ??= CreateOwnedWindow(
                new SwshHatchWindow(_mainWindow, () => ManualController, () => IsAutomationRunning),
                () => _swshHatchWindow = null);
            ShowOrActivate(_swshHatchWindow);
        }

        private void ShowGameplayRecorderWindow()
        {
            _gameplayRecorderWindow ??= CreateOwnedWindow(new GameplayRecorderWindow(_mainWindow), () => _gameplayRecorderWindow = null);
            ShowOrActivate(_gameplayRecorderWindow);
        }

        private T CreateOwnedWindow<T>(T window, Action onClosed)
            where T : Window
        {
            window.Owner = _mainWindow;
            window.Closed += (_, _) => onClosed();
            return window;
        }

        private static void ShowOrActivate(Window window)
        {
            if (!window.IsVisible)
            {
                window.Show();
            }
            else
            {
                window.Activate();
            }
        }
    }
}
