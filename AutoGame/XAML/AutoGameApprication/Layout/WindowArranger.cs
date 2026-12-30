using System.Windows;
using System.Windows.Media;

namespace AutoGameApprication.Layout
{
    /// <summary>画面（ウィンドウ）を WindowLayout の場所へ動かす。</summary>
    public static class WindowArranger
    {
        /// <summary>開いている画面を全部、決まった場所へ並べ直す（「表示 → 画面を並べ直す」）。</summary>
        public static void ArrangeAll()
        {
            foreach (Window window in Application.Current.Windows)
            {
                if (window is ISlotWindow && window.IsVisible)
                {
                    Arrange(window);
                }
            }
        }

        /// <summary>今の画面の大きさと、ログを開いているかに合わせた並べ方。</summary>
        /// <param name="openingLog">これからログを開くところか（まだ表示されていない）。</param>
        public static WindowLayout Current(bool openingLog = false) => WindowLayout.Compute(
            SystemParameters.WorkArea,
            openingLog || Application.Current.Windows.OfType<Window>().Any(window => window is ISlotWindow { Slot: LayoutSlot.Log } && window.IsVisible));

        /// <summary>画面を決まった場所と大きさにする。開く前に呼んでよい。</summary>
        public static void Arrange(Window window)
        {
            if (window is not ISlotWindow { Slot: var slot })
            {
                return;
            }

            WindowLayout layout = Current(slot == LayoutSlot.Log);
            Rect place = layout[slot];
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.WindowState = WindowState.Normal;
            window.Left = place.X;
            window.Top = place.Y;
            window.Width = place.Width;
            window.Height = place.Height;
            if (window.IsLoaded)
            {
                Scale(window, layout.Scale);
            }
            else
            {
                window.Loaded += (_, _) => Scale(window, layout.Scale);
            }
        }

        /// <summary>赤い額縁ごと中身を縮める。</summary>
        private static void Scale(Window window, double scale)
        {
            if (VisualTreeHelper.GetChildrenCount(window) > 0 && VisualTreeHelper.GetChild(window, 0) is FrameworkElement root)
            {
                root.LayoutTransform = scale < 1 ? new ScaleTransform(scale, scale) : Transform.Identity;
            }
        }
    }
}
