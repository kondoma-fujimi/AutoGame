using System.Windows;
using AutoGameApprication.Layout;

namespace AutoGameApprication
{
    public partial class LogWindow : Window, ISlotWindow
    {
        public LayoutSlot Slot => LayoutSlot.Log;

        public LogWindow()
        {
            InitializeComponent();
            foreach (string entry in AppLog.GetEntries())
            {
                LogListBox.Items.Add(entry);
            }

            AppLog.EntryAdded += AppLog_EntryAdded;
            Closed += (_, _) => AppLog.EntryAdded -= AppLog_EntryAdded;
        }

        private void AppLog_EntryAdded(object? sender, string entry)
        {
            // 画面側の処理を待たない。待つと、スティックを倒した直後のログで自動操作が止まり、離すのが遅れる。
            Dispatcher.BeginInvoke(() =>
            {
                LogListBox.Items.Add(entry);
                LogListBox.ScrollIntoView(LogListBox.Items[^1]);
            });
        }
    }
}
