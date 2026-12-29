using System.IO;
using System.Text.Json;

namespace AutoGameApprication.Projects
{
    /// <summary>既存プロジェクト一覧に表示する 1 件分の情報。</summary>
    public sealed class RecentProject
    {
        public string FilePath { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public string GameTitle { get; set; } = string.Empty;
        public DateTime LastOpened { get; set; }

        public bool Exists => File.Exists(FilePath);

        public string LastOpenedText => LastOpened == default ? string.Empty : LastOpened.ToString("yyyy/MM/dd HH:mm");
    }

    /// <summary>
    /// プロジェクトファイルの読み書きと、一度開いたプロジェクトの一覧（履歴）を管理する。
    /// プロジェクトファイル: 既定は ドキュメント\AutoGame\Projects\&lt;プロジェクト名&gt;.auto_gprjct
    /// 履歴: %LOCALAPPDATA%\AutoGame\recent_projects.json
    /// </summary>
    public static class ProjectStore
    {
        /// <summary>プロジェクトファイルの拡張子（中身は JSON）。設計資料のプロジェクト選択画面に合わせる。</summary>
        public const string FileExtension = ".auto_gprjct";

        /// <summary>ファイルを開くダイアログのフィルター。以前の設定ファイル（*.json）も開ける。</summary>
        public const string OpenFileFilter =
            "AutoGameプロジェクト (*.auto_gprjct;*.json)|*.auto_gprjct;*.json|すべてのファイル (*.*)|*.*";

        public const string SaveFileFilter = "AutoGameプロジェクト (*.auto_gprjct)|*.auto_gprjct";
        private const int MaxRecentProjects = 30;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        public static string DefaultProjectDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "AutoGame",
            "Projects");

        /// <summary>プロジェクトを開く・保存するダイアログで最初に開くフォルダー（無ければ作る。作れなければドキュメント）。</summary>
        public static string DialogInitialDirectory
        {
            get
            {
                try
                {
                    Directory.CreateDirectory(DefaultProjectDirectory);
                    return DefaultProjectDirectory;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                }
            }
        }

        private static string RecentProjectsFilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AutoGame",
            "recent_projects.json");

        public static GameSettings Load(string filePath)
        {
            string json = File.ReadAllText(filePath);
            GameSettings? settings = JsonSerializer.Deserialize<GameSettings>(json);
            if (settings is null ||
                string.IsNullOrWhiteSpace(settings.GameTitle) ||
                string.IsNullOrWhiteSpace(settings.OutputDirectory) ||
                string.IsNullOrWhiteSpace(settings.ComPortName) ||
                (settings.CaptureDeviceIndex < 0 && string.IsNullOrWhiteSpace(settings.CaptureDeviceName)))
            {
                throw new InvalidDataException("設定ファイルにゲームタイトル、出力先、COMポート、キャプチャデバイスを指定してください。");
            }

            // 古い設定ファイルには無い項目を補う
            settings.CaptureDeviceName ??= string.Empty;
            settings.GameTitleId ??= string.Empty;
            settings.EggHatch ??= new EggHatching.EggHatchSettings();
            settings.EggHatch.Normalize();
            settings.Navigation?.Map?.Normalize();
            if (string.IsNullOrWhiteSpace(settings.ProjectName))
            {
                settings.ProjectName = Path.GetFileNameWithoutExtension(filePath);
            }

            return settings;
        }

        public static void Save(GameSettings settings, string filePath)
        {
            if (string.IsNullOrWhiteSpace(settings.ProjectName))
            {
                settings.ProjectName = Path.GetFileNameWithoutExtension(filePath);
            }

            string? directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(filePath, JsonSerializer.Serialize(settings, JsonOptions));
        }

        /// <summary>既定フォルダー内で、まだ使われていないプロジェクトファイルのパスを返す。</summary>
        public static string CreateDefaultFilePath(string projectName)
        {
            string baseName = MakeSafeFileName(projectName);
            string path = Path.Combine(DefaultProjectDirectory, $"{baseName}{FileExtension}");
            for (int number = 2; File.Exists(path); number++)
            {
                path = Path.Combine(DefaultProjectDirectory, $"{baseName} ({number}){FileExtension}");
            }

            return path;
        }

        /// <summary>履歴を新しい順で返す。</summary>
        public static List<RecentProject> LoadRecentProjects()
        {
            try
            {
                if (!File.Exists(RecentProjectsFilePath))
                {
                    return new List<RecentProject>();
                }

                List<RecentProject>? projects = JsonSerializer.Deserialize<List<RecentProject>>(
                    File.ReadAllText(RecentProjectsFilePath));
                return (projects ?? new List<RecentProject>())
                    .Where(project => !string.IsNullOrWhiteSpace(project.FilePath))
                    .OrderByDescending(project => project.LastOpened)
                    .ToList();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                AppLog.Write($"プロジェクト履歴を読み込めませんでした: {exception.Message}");
                return new List<RecentProject>();
            }
        }

        /// <summary>開いた・保存したプロジェクトを履歴の先頭に記録する。</summary>
        public static void AddRecentProject(string filePath, GameSettings settings)
        {
            string fullPath = Path.GetFullPath(filePath);
            List<RecentProject> projects = LoadRecentProjects();
            projects.RemoveAll(project => IsSamePath(project.FilePath, fullPath));
            projects.Insert(0, new RecentProject
            {
                FilePath = fullPath,
                ProjectName = settings.ProjectName,
                GameTitle = settings.GameTitle,
                LastOpened = DateTime.Now
            });
            SaveRecentProjects(projects.Take(MaxRecentProjects).ToList());
        }

        /// <summary>履歴から外す（プロジェクトファイル自体は消さない）。</summary>
        public static void RemoveRecentProject(string filePath)
        {
            List<RecentProject> projects = LoadRecentProjects();
            projects.RemoveAll(project => IsSamePath(project.FilePath, filePath));
            SaveRecentProjects(projects);
        }

        private static void SaveRecentProjects(List<RecentProject> projects)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RecentProjectsFilePath)!);
                File.WriteAllText(RecentProjectsFilePath, JsonSerializer.Serialize(projects, JsonOptions));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"プロジェクト履歴を保存できませんでした: {exception.Message}");
            }
        }

        private static bool IsSamePath(string left, string right)
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }

        public static string MakeSafeFileName(string name)
        {
            foreach (char invalidCharacter in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(invalidCharacter, '_');
            }

            name = name.Trim();
            return string.IsNullOrWhiteSpace(name) ? "AutoGameProject" : name;
        }
    }
}
