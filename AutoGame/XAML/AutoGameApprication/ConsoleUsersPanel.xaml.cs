using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AutoGameApprication.EggHatching;

namespace AutoGameApprication
{
    /// <summary>ソフトごとの Switch のユーザーと、使うソフトを決める欄。Discord の返事に付ける画像も、この欄だけを描いて作る。</summary>
    public partial class ConsoleUsersPanel : UserControl
    {
        private const double PictureWidth = 528;
        private const double PictureZoom = 2;

        private readonly Dictionary<string, TextBox> _userBoxes = new();

        public ConsoleUsersPanel()
        {
            InitializeComponent();
            ConsoleUserSettings users = ConsoleUserSettings.Load();
            foreach (string software in ConsoleUserSettings.Software)
            {
                var box = new TextBox { Text = users.UserOf(software), MaxLength = 20, Margin = new Thickness(4, 2, 0, 2) };
                AutomationProperties.SetName(box, $"{software} のユーザー");
                var label = new TextBlock { Text = $"{software}：", Width = 110, VerticalAlignment = VerticalAlignment.Center };
                var row = new DockPanel();
                row.Children.Add(label);
                row.Children.Add(box);
                UserRows.Children.Add(row);
                _userBoxes[software] = box;
            }

            GameComboBox.ItemsSource = ConsoleUserSettings.Games;
            GameComboBox.SelectedItem = users.Game;
        }

        public void Save() => new ConsoleUserSettings
        {
            Users = _userBoxes.ToDictionary(item => item.Key, item => ConsoleUserSettings.Clean(item.Value.Text) ?? string.Empty),
            Game = GameComboBox.SelectedItem as string ?? ConsoleUserSettings.Games[0]
        }.Save();

        /// <summary>
        /// 保存してある設定を入れたこの欄を、PNG の画像にする（画面のスレッドで呼ぶ）。
        /// 設定の画面を写すのではなく、この欄だけを新しく作って描くので、Bot のトークンや Webhook の URL が写ることはない。
        /// </summary>
        public static byte[] RenderSaved()
        {
            var frame = new Border
            {
                Width = PictureWidth,
                Padding = new Thickness(16),
                Background = (Brush)Application.Current.FindResource("DexScreenBrush"),
                Child = new ConsoleUsersPanel()
            };
            TextElement.SetForeground(frame, (Brush)Application.Current.FindResource("DexScreenTextBrush"));
            frame.Measure(new Size(PictureWidth, double.PositiveInfinity));
            frame.Arrange(new Rect(frame.DesiredSize));
            frame.UpdateLayout();
            var bitmap = new RenderTargetBitmap(
                (int)Math.Ceiling(frame.ActualWidth * PictureZoom), (int)Math.Ceiling(frame.ActualHeight * PictureZoom),
                96 * PictureZoom, 96 * PictureZoom, PixelFormats.Pbgra32);
            bitmap.Render(frame);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var png = new MemoryStream();
            encoder.Save(png);
            return png.ToArray();
        }
    }
}
