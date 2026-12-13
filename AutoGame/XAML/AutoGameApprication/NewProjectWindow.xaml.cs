using AutoGameApprication.Controller;
using AutoGameApprication.Projects;
using System.Windows;

namespace AutoGameApprication
{
    /// <summary>
    /// 新規プロジェクトの名前とゲームタイトルを選ぶダイアログ。
    /// </summary>
    public partial class NewProjectWindow : Window
    {
        public NewProjectWindow()
        {
            InitializeComponent();
            ProjectNameTextBox.Text = "新規プロジェクト";

            IReadOnlyList<GameControllerProfile> profiles = GameTitleCatalog.Profiles;
            GameTitleComboBox.ItemsSource = profiles;
            GameTitleComboBox.SelectedIndex = profiles.Count > 0 ? 0 : -1;
            InfoText.Text = profiles.Count == 0
                ? $"ゲームタイトルの設定が見つかりません。\n{GameTitleCatalog.DirectoryPath} を確認してください。"
                : $"保存先: {ProjectStore.DefaultProjectDirectory}";

            Loaded += (_, _) =>
            {
                ProjectNameTextBox.Focus();
                ProjectNameTextBox.SelectAll();
            };
        }

        public string ProjectName { get; private set; } = string.Empty;

        public GameControllerProfile? SelectedProfile { get; private set; }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            string projectName = ProjectNameTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(projectName))
            {
                MessageBox.Show(this, "プロジェクト名を入力してください。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (GameTitleComboBox.SelectedItem is not GameControllerProfile profile)
            {
                MessageBox.Show(this, "ゲームタイトルを選択してください。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ProjectName = projectName;
            SelectedProfile = profile;
            DialogResult = true;
        }
    }
}
