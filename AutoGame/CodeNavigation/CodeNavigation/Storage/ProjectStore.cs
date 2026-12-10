using System.Text.Json;

namespace CodeNavigation.Storage;

public sealed record SavedProject(string RootPath, string Name, DateTime LastOpenedUtc);

public sealed class ProjectStore
{
    private readonly object _sync = new();
    private readonly string _storePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AutoGame",
        "CodeNavigation",
        "projects.json");

    public IReadOnlyList<SavedProject> GetSavedProjects()
    {
        lock (_sync)
        {
            return ReadData().Projects!
                .OrderByDescending(project => project.LastOpenedUtc)
                .ToList();
        }
    }

    public void SaveProject(string rootPath)
    {
        var fullPath = Path.GetFullPath(rootPath);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"プロジェクトフォルダーが見つかりません: {fullPath}");
        }

        var name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name))
        {
            name = fullPath;
        }

        lock (_sync)
        {
            var data = ReadData();
            var projects = data.Projects!;
            var existing = projects.FindIndex(project =>
                string.Equals(project.RootPath, fullPath, StringComparison.OrdinalIgnoreCase));
            var savedProject = new SavedProject(fullPath, name, DateTime.UtcNow);
            if (existing >= 0)
            {
                projects[existing] = savedProject;
            }
            else
            {
                projects.Add(savedProject);
            }

            WriteData(data);
        }
    }

    public string GetNote(string rootPath, string relativeFilePath)
    {
        lock (_sync)
        {
            return ReadData().Notes!.TryGetValue(GetNoteKey(rootPath, relativeFilePath), out var note)
                ? note
                : string.Empty;
        }
    }

    public void SaveNote(string rootPath, string relativeFilePath, string note)
    {
        lock (_sync)
        {
            var data = ReadData();
            data.Notes![GetNoteKey(rootPath, relativeFilePath)] = note;
            WriteData(data);
        }
    }

    private StoreData ReadData()
    {
        if (!File.Exists(_storePath))
        {
            return new StoreData();
        }

        var data = JsonSerializer.Deserialize<StoreData>(File.ReadAllText(_storePath));
        if (data is null)
        {
            throw new InvalidDataException("保存済みプロジェクトのデータを読み込めません。");
        }

        data.Projects ??= [];
        data.Notes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return data;
    }

    private void WriteData(StoreData data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
        File.WriteAllText(_storePath, JsonSerializer.Serialize(data, new JsonSerializerOptions
        {
            WriteIndented = true
        }));
    }

    private static string GetNoteKey(string rootPath, string relativeFilePath)
    {
        var normalizedRoot = Path.GetFullPath(rootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
        var normalizedRelativePath = relativeFilePath
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .ToUpperInvariant();
        return $"{normalizedRoot}|{normalizedRelativePath}";
    }

    private sealed class StoreData
    {
        public List<SavedProject>? Projects { get; set; } = [];
        public Dictionary<string, string>? Notes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
