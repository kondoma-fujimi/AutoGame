using System.Windows;

namespace AutoGameApprication.EggHatching
{
    /// <summary>ボックス選択コンボボックスのリスト（ボックス名）を編集する画面。</summary>
    public partial class BoxNameEditorWindow : Window
    {
        public List<string> BoxNames { get; private set; }

        public BoxNameEditorWindow(IEnumerable<string> boxNames)
        {
            BoxNames = boxNames.ToList();
            InitializeComponent();
            BoxNamesTextBox.Text = string.Join(Environment.NewLine, BoxNames);
        }

        private void ResetButton_Click(object sender, RoutedEventArgs e)
        {
            BoxNamesTextBox.Text = string.Join(Environment.NewLine, EggHatchSettings.CreateDefaultBoxNames());
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            List<string> names = BoxNamesTextBox.Text
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)
                .Select(name => name.Trim())
                .Where(name => name.Length > 0)
                .ToList();
            if (names.Count == 0)
            {
                MessageBox.Show(this, "ボックス名を1つ以上入力してください。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            BoxNames = names;
            DialogResult = true;
        }
    }
}
