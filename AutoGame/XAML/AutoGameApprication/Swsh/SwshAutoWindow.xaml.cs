using System.Windows;
using AutoGameApprication.Layout;

namespace AutoGameApprication.Swsh
{
    /// <summary>
    /// ソード・シールドのプロジェクトで「Auto」を押した時の画面。上のメニューで機能を選び、下にその画面を出す。
    /// スカーレット・バイオレットは AutoGameWindow。どちらを開くかは ControlWindow.ShowAutoWindow が決める。
    /// </summary>
    public partial class SwshAutoWindow : Window, ISlotWindow
    {
        public LayoutSlot Slot => LayoutSlot.Auto;

        public SwshAutoWindow()
        {
            InitializeComponent();
            HatchModeButton.IsChecked = true;
        }

        private void ModeButton_Checked(object sender, RoutedEventArgs e) => ShowMode();

        private void ShowMode() =>
            HatchPanel.Visibility = HatchModeButton.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }
}
