using AutoGameApprication.Projects;
using Microsoft.Win32;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;

namespace AutoGameApprication
{
    public partial class ProjectSelectionWindow : Window
    {
        public ProjectSelectionWindow()
        {
            InitializeComponent();
            RefreshProjectList();
        }

        private void RefreshProjectList()
        {
            List<RecentProject> projects = ProjectStore.LoadRecentProjects();
            ProjectListBox.ItemsSource = projects;
            EmptyListText.Visibility = projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateButtons();
        }

        private void UpdateButtons()
        {
            bool hasSelection = ProjectListBox.SelectedItem is RecentProject;
            OpenButton.IsEnabled = hasSelection;
            RemoveButton.IsEnabled = hasSelection;
        }

        private void NewProjectButton_Click(object sender, RoutedEventArgs e)
        {
            var newProjectWindow = new NewProjectWindow
            {
                Owner = this
            };
            if (newProjectWindow.ShowDialog() != true || newProjectWindow.SelectedProfile is null)
            {
                return;
            }

            var settings = new GameSettings
            {
                ProjectName = newProjectWindow.ProjectName,
                GameTitleId = newProjectWindow.SelectedProfile.Id,
                GameTitle = newProjectWindow.SelectedProfile.DisplayName
            };

            var comPortWindow = new ComPortSelectionWindow(settings.ComPortName)
            {
                Owner = this
            };

            if (comPortWindow.ShowDialog() != true ||
                string.IsNullOrWhiteSpace(comPortWindow.SelectedPort))
            {
                return;
            }

            settings.ComPortName = comPortWindow.SelectedPort;

            string filePath = ProjectStore.CreateDefaultFilePath(settings.ProjectName);
            try
            {
                ProjectStore.Save(settings, filePath);
                AppLog.Write($"新規プロジェクトを作成しました: {filePath} ({settings.GameTitle})");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"新規プロジェクトを保存できませんでした: {exception.Message}");
                MessageBox.Show(this, $"プロジェクトを保存できませんでした。\n{exception.Message}", "保存エラー", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            OpenProject(settings, filePath);
        }

        private void OpenButton_Click(object sender, RoutedEventArgs e)
        {
            OpenSelectedProject();
        }

        private void ProjectListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            OpenSelectedProject();
        }

        private void ProjectListBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            UpdateButtons();
        }

        private void OpenSelectedProject()
        {
            if (ProjectListBox.SelectedItem is not RecentProject project)
            {
                return;
            }

            if (!project.Exists)
            {
                MessageBoxResult result = MessageBox.Show(
                    this,
                    $"プロジェクトファイルが見つかりません。\n{project.FilePath}\n\n一覧から削除しますか？",
                    "プロジェクトを開く",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (result == MessageBoxResult.Yes)
                {
                    ProjectStore.RemoveRecentProject(project.FilePath);
                    RefreshProjectList();
                }

                return;
            }

            OpenProjectFile(project.FilePath);
        }

        private void BrowseButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "プロジェクトを開く",
                Filter = ProjectStore.OpenFileFilter,
                CheckFileExists = true,
                InitialDirectory = Directory.Exists(ProjectStore.DefaultProjectDirectory)
                    ? ProjectStore.DefaultProjectDirectory
                    : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };

            if (dialog.ShowDialog(this) == true)
            {
                OpenProjectFile(dialog.FileName);
            }
        }

        private void RemoveButton_Click(object sender, RoutedEventArgs e)
        {
            if (ProjectListBox.SelectedItem is not RecentProject project)
            {
                return;
            }

            MessageBoxResult result = MessageBox.Show(
                this,
                $"「{project.ProjectName}」を一覧から削除しますか？\nプロジェクトファイルは削除されません。",
                "一覧から削除",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes)
            {
                return;
            }

            ProjectStore.RemoveRecentProject(project.FilePath);
            RefreshProjectList();
        }

        private void OpenProjectFile(string filePath)
        {
            GameSettings settings;
            try
            {
                settings = ProjectStore.Load(filePath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                AppLog.Write($"プロジェクトを開けませんでした: {exception.Message}");
                MessageBox.Show(this, $"プロジェクトを開けませんでした。\n{exception.Message}", "プロジェクトを開く", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            AppLog.Write($"プロジェクトを開きました: {filePath} ({settings.GameTitle})");
            OpenProject(settings, filePath);
        }

        private void OpenProject(GameSettings settings, string filePath)
        {
            ProjectStore.AddRecentProject(filePath, settings);
            var gameWindow = new MainWindow(settings, filePath);
            Application.Current.MainWindow = gameWindow;
            gameWindow.Show();
            Close();
        }
    }
}
