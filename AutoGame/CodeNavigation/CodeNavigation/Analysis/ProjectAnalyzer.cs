using System.Text.RegularExpressions;

namespace CodeNavigation.Analysis;

public sealed class AnalyzedFile
{
    public required string FullPath { get; init; }
    public required string RelativePath { get; init; }
    public required string Language { get; init; }
    public List<string> References { get; } = [];
    public List<AnalyzedSymbol> Symbols { get; } = [];
}

public sealed class AnalyzedSymbol
{
    public required string Name { get; init; }
    public required string Kind { get; init; }
    public required string FilePath { get; init; }
    public required string RelativePath { get; init; }
    public required int Line { get; init; }
    public required string Signature { get; init; }
    public List<AnalyzedSymbol> Callers { get; } = [];
    public List<AnalyzedSymbol> Callees { get; } = [];
    internal HashSet<string> CallNames { get; } = new(StringComparer.Ordinal);
    internal bool IsCallable => Kind == "関数";
}

public sealed record ProjectFeature(
    string Title,
    string Kind,
    AnalyzedFile File,
    int Line,
    AnalyzedSymbol? Symbol = null);

public sealed class ProjectAnalysis
{
    public required IReadOnlyList<AnalyzedFile> Files { get; init; }
    public required IReadOnlyList<AnalyzedSymbol> Symbols { get; init; }
    public required IReadOnlyList<ProjectFeature> Features { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
}

public sealed record DiagramNode(
    string Id,
    string Label,
    string Detail,
    string FilePath,
    int FileCount,
    double X,
    double Y,
    AnalyzedSymbol? Symbol = null);

public sealed record DiagramEdge(string SourceId, string TargetId, int Count);

public sealed class ProjectDiagram
{
    public required IReadOnlyList<DiagramNode> Nodes { get; init; }
    public required IReadOnlyList<DiagramEdge> Edges { get; init; }
    public required IReadOnlyDictionary<string, DiagramNode> NodesById { get; init; }
    public required double Width { get; init; }
    public required double Height { get; init; }
}

public static class ProjectAnalyzer
{
    private const long MaxFileSize = 1024 * 1024;
    private const long MaxTotalAnalysisSize = 64 * 1024 * 1024;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".c", ".h", ".cc", ".cpp", ".cxx", ".hpp", ".hh", ".hxx",
        ".cs", ".razor", ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx",
        ".md", ".markdown", ".html", ".htm", ".xhtml", ".xml", ".xaml",
        ".json", ".css", ".scss", ".py", ".mk"
    };

    private static readonly HashSet<string> IgnoredCallNames = new(StringComparer.Ordinal)
    {
        "if", "else", "for", "foreach", "while", "do", "switch", "catch", "finally",
        "lock", "using", "return", "throw", "new", "sizeof", "typeof", "nameof",
        "checked", "unchecked", "fixed", "unsafe", "await", "yield", "typeof"
    };

    private static readonly Regex FunctionPattern = new(
        @"(?m)^[ \t]*(?:(?:export|default|declare|async|public|protected|private|internal|static|virtual|override|abstract|sealed|extern|partial|unsafe|synchronized|inline|constexpr|friend|operator|new|final)\s+)*(?:(?:[\w$~*&?.:<>,\[\]]+\s+)*)(?<name>@?[\w$~]+)\s*(?:<[^>\r\n{};]+>)?\s*\((?<parameters>[^{};]*)\)\s*(?:(?:const|noexcept)\s*)?(?:where\b[^{};]*\s*)?(?<body>\{|=>)",
        RegexOptions.Compiled);

    private static readonly Regex ArrowFunctionPattern = new(
        @"(?m)^[ \t]*(?:(?:export|default|declare)\s+)*(?:const|let|var)\s+(?<name>[\w$]+)\s*=\s*(?:async\s*)?(?<parameters>\([^;{}]*\)|[\w$]+)\s*=>\s*(?<body>\{|[^;\r\n]+)",
        RegexOptions.Compiled);

    private static readonly Regex TypePattern = new(
        @"\b(class|struct|interface|enum|record)\s+(?<name>[@\w$]+)",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownHeadingPattern = new(
        @"(?m)^[ \t]{0,3}#{1,6}[ \t]+(?<title>.+?)[ \t]*#*[ \t]*$",
        RegexOptions.Compiled);

    private static readonly Regex HtmlHeadingPattern = new(
        @"(?is)<h[1-6]\b[^>]*>(?<title>.*?)</h[1-6]\s*>",
        RegexOptions.Compiled);

    private static readonly Regex MakeTargetPattern = new(
        @"(?m)^(?<target>[A-Za-z0-9_./%-]+)\s*:(?![=])(?<dependencies>[^\r\n]*)$",
        RegexOptions.Compiled);

    private static readonly Regex CallPattern = new(
        @"\b(?<name>@?[\w$~]+)\s*\(",
        RegexOptions.Compiled);

    public static bool IsSupportedFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("Makefile", StringComparison.OrdinalIgnoreCase)
            || name.Equals("GNUmakefile", StringComparison.OrdinalIgnoreCase)
            || name.Equals("makefile", StringComparison.OrdinalIgnoreCase)
            || SupportedExtensions.Contains(Path.GetExtension(path));
    }

    public static ProjectAnalysis Analyze(string rootPath, IReadOnlyList<string> paths)
    {
        var files = new List<AnalyzedFile>(paths.Count);
        var symbols = new List<AnalyzedSymbol>();
        var features = new List<ProjectFeature>();
        var warnings = new List<string>();
        long analyzedBytes = 0;
        var analysisLimitReached = false;

        foreach (var path in paths)
        {
            var file = new AnalyzedFile
            {
                FullPath = path,
                RelativePath = Path.GetRelativePath(rootPath, path),
                Language = GetLanguage(path)
            };
            files.Add(file);

            if (analysisLimitReached)
            {
                continue;
            }

            try
            {
                var fileInfo = new FileInfo(path);
                if (fileInfo.Length > MaxFileSize)
                {
                    warnings.Add($"{file.RelativePath}: 1 MB を超えるため解析を省略しました。");
                    continue;
                }

                if (analyzedBytes + fileInfo.Length > MaxTotalAnalysisSize)
                {
                    warnings.Add("解析データが64 MBを超えたため、以降のファイルの解析を省略しました。");
                    analysisLimitReached = true;
                    continue;
                }

                var content = File.ReadAllText(path);
                analyzedBytes += fileInfo.Length;
                AnalyzeFile(file, content, symbols, features);
            }
            catch (UnauthorizedAccessException exception)
            {
                warnings.Add($"{file.RelativePath}: 読み取り権限がありません ({exception.Message})");
            }
            catch (IOException exception)
            {
                warnings.Add($"{file.RelativePath}: 読み込みに失敗しました ({exception.Message})");
            }
        }

        ResolveCallGraph(symbols);
        return new ProjectAnalysis
        {
            Files = files,
            Symbols = symbols,
            Features = features,
            Warnings = warnings
        };
    }

    public static ProjectDiagram BuildFunctionDiagram(
        IReadOnlyList<AnalyzedSymbol> symbols,
        string filePath)
    {
        var fileFunctions = symbols
            .Where(symbol => symbol.Kind == "関数"
                && string.Equals(symbol.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(symbol => symbol.Line)
            .Take(100)
            .ToList();
        var localFunctionSet = fileFunctions.ToHashSet();
        var externalCallees = fileFunctions
            .SelectMany(symbol => symbol.Callees)
            .Where(callee => !localFunctionSet.Contains(callee))
            .Distinct()
            .Take(Math.Max(0, 100 - fileFunctions.Count))
            .ToList();
        if (fileFunctions.Count == 0)
        {
            return CreateDiagram([], [], 800, 240);
        }

        var nodes = fileFunctions.Select((symbol, index) => CreateFunctionNode(symbol, 40, index))
            .Concat(externalCallees.Select((symbol, index) => CreateFunctionNode(symbol, 390, index)))
            .ToList();
        var nodeIds = nodes.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
        var edges = fileFunctions
            .SelectMany(symbol => symbol.Callees
                .Where(callee => nodeIds.Contains(GetSymbolId(callee)))
                .Select(callee => new DiagramEdge(GetSymbolId(symbol), GetSymbolId(callee), 1)))
            .Distinct()
            .ToList();

        var rows = Math.Max(fileFunctions.Count, externalCallees.Count);
        return CreateDiagram(nodes, edges, 700, 80 + rows * 100);
    }

    public static string GetSymbolId(AnalyzedSymbol symbol) =>
        $"{symbol.FilePath}|{symbol.Line}|{symbol.Name}";

    private static DiagramNode CreateFunctionNode(AnalyzedSymbol symbol, double x, int row) =>
        new(
            GetSymbolId(symbol),
            symbol.Name,
            $"{symbol.RelativePath}:{symbol.Line}",
            symbol.FilePath,
            1,
            x,
            36 + row * 100,
            symbol);

    private static ProjectDiagram CreateDiagram(
        IReadOnlyList<DiagramNode> nodes,
        IReadOnlyList<DiagramEdge> edges,
        double width,
        double height)
    {
        return new ProjectDiagram
        {
            Nodes = nodes,
            Edges = edges,
            NodesById = nodes.ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase),
            Width = width,
            Height = height
        };
    }

    private static void AnalyzeFile(
        AnalyzedFile file,
        string content,
        List<AnalyzedSymbol> allSymbols,
        List<ProjectFeature> features)
    {
        CollectReferences(file, content);
        var maskedContent = MaskCommentsAndStrings(content);

        if (IsMakefile(file.FullPath))
        {
            foreach (Match match in MakeTargetPattern.Matches(content))
            {
                var name = match.Groups["target"].Value;
                if (name.StartsWith(".", StringComparison.Ordinal) || name.Contains('%'))
                {
                    continue;
                }

                var line = GetLineNumber(content, match.Index);
                var symbol = new AnalyzedSymbol
                {
                    Name = name,
                    Kind = "Make ターゲット",
                    FilePath = file.FullPath,
                    RelativePath = file.RelativePath,
                    Line = line,
                    Signature = match.Value.Trim()
                };
                file.Symbols.Add(symbol);
                features.Add(new ProjectFeature(name, "Make ターゲット", file, line, symbol));
            }

            return;
        }

        if (file.Language is "C" or "C++" or "C#" or "JavaScript" or "TypeScript")
        {
            foreach (Match match in TypePattern.Matches(maskedContent))
            {
                var name = match.Groups["name"].Value.TrimStart('@');
                var kind = match.Groups[1].Value;
                var symbol = new AnalyzedSymbol
                {
                    Name = name,
                    Kind = kind,
                    FilePath = file.FullPath,
                    RelativePath = file.RelativePath,
                    Line = GetLineNumber(content, match.Index),
                    Signature = match.Value.Trim()
                };
                file.Symbols.Add(symbol);
                allSymbols.Add(symbol);
                features.Add(new ProjectFeature(name, kind, file, symbol.Line, symbol));
            }

            var declarations = new List<Match>();
            declarations.AddRange(FunctionPattern.Matches(maskedContent).Cast<Match>());
            if (file.Language is "JavaScript" or "TypeScript")
            {
                declarations.AddRange(ArrowFunctionPattern.Matches(maskedContent).Cast<Match>());
            }

            foreach (var match in declarations.OrderBy(match => match.Index))
            {
                var name = match.Groups["name"].Value.TrimStart('@');
                if (IgnoredCallNames.Contains(name))
                {
                    continue;
                }

                var bodyGroup = match.Groups["body"];
                var bodyStart = bodyGroup.Index;
                var bodyEnd = FindBodyEnd(maskedContent, bodyStart, bodyGroup.Value == "{");
                var signature = GetSignature(content, match.Index, bodyStart);
                var line = GetLineNumber(content, match.Index);

                var symbol = new AnalyzedSymbol
                {
                    Name = name,
                    Kind = "関数",
                    FilePath = file.FullPath,
                    RelativePath = file.RelativePath,
                    Line = line,
                    Signature = signature
                };
                var body = maskedContent[bodyStart..bodyEnd];
                foreach (Match call in CallPattern.Matches(body))
                {
                    var callName = call.Groups["name"].Value.TrimStart('@');
                    if (!IgnoredCallNames.Contains(callName))
                    {
                        symbol.CallNames.Add(callName);
                    }
                }

                file.Symbols.Add(symbol);
                allSymbols.Add(symbol);
                features.Add(new ProjectFeature(name, "関数", file, line, symbol));
            }
        }

        if (file.Language == "Markdown")
        {
            foreach (Match match in MarkdownHeadingPattern.Matches(content))
            {
                features.Add(new ProjectFeature(
                    match.Groups["title"].Value.Trim(),
                    "Markdown 見出し",
                    file,
                    GetLineNumber(content, match.Index)));
            }
        }
        else if (file.Language == "HTML")
        {
            foreach (Match match in HtmlHeadingPattern.Matches(content))
            {
                var title = Regex.Replace(match.Groups["title"].Value, "<[^>]+>", string.Empty).Trim();
                if (title.Length > 0)
                {
                    features.Add(new ProjectFeature(title, "HTML 見出し", file, GetLineNumber(content, match.Index)));
                }
            }
        }
    }

    private static void CollectReferences(AnalyzedFile file, string content)
    {
        Regex[] patterns = file.Language switch
        {
            "C" or "C++" =>
            [
                new Regex(@"(?m)^\s*#\s*include\s*[<""](?<target>[^>""]+)[>""]", RegexOptions.Compiled)
            ],
            "C#" =>
            [
                new Regex(@"(?m)^\s*using\s+(?:static\s+)?(?<target>[\w.]+)", RegexOptions.Compiled)
            ],
            "JavaScript" or "TypeScript" =>
            [
                new Regex(@"(?m)^\s*import\s+(?:.*?\s+from\s+)?[""'](?<target>[^""']+)[""']", RegexOptions.Compiled)
            ],
            "HTML" =>
            [
                new Regex(@"(?is)\b(?:src|href)\s*=\s*[""'](?<target>[^""']+)[""']", RegexOptions.Compiled)
            ],
            _ => []
        };

        foreach (var pattern in patterns)
        {
            foreach (Match match in pattern.Matches(content))
            {
                var target = match.Groups["target"].Value;
                if (!file.References.Contains(target, StringComparer.OrdinalIgnoreCase))
                {
                    file.References.Add(target);
                }
            }
        }
    }

    private static void ResolveCallGraph(IReadOnlyList<AnalyzedSymbol> symbols)
    {
        var functionsByName = symbols
            .Where(symbol => symbol.IsCallable)
            .GroupBy(symbol => symbol.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        foreach (var caller in symbols.Where(symbol => symbol.IsCallable))
        {
            foreach (var callName in caller.CallNames)
            {
                if (!functionsByName.TryGetValue(callName, out var matches))
                {
                    continue;
                }

                var sameFileMatches = matches
                    .Where(match => string.Equals(match.FilePath, caller.FilePath, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var resolved = sameFileMatches.Count > 0 ? sameFileMatches : matches;
                foreach (var callee in resolved.Take(8))
                {
                    if (!caller.Callees.Contains(callee))
                    {
                        caller.Callees.Add(callee);
                        callee.Callers.Add(caller);
                    }
                }
            }
        }
    }

    private static int FindBodyEnd(string content, int bodyStart, bool isBlock)
    {
        if (!isBlock)
        {
            var semicolon = content.IndexOf(';', bodyStart);
            var newline = content.IndexOf('\n', bodyStart);
            var end = semicolon >= 0 ? semicolon : content.Length;
            if (newline >= 0 && newline < end)
            {
                end = newline;
            }

            return Math.Max(bodyStart, end);
        }

        var depth = 0;
        for (var index = bodyStart; index < content.Length; index++)
        {
            if (content[index] == '{')
            {
                depth++;
            }
            else if (content[index] == '}' && --depth == 0)
            {
                return index + 1;
            }
        }

        return content.Length;
    }

    private static string GetSignature(string content, int start, int bodyStart)
    {
        var raw = content[start..bodyStart]
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        return Regex.Replace(raw, @"\s+", " ");
    }

    private static int GetLineNumber(string content, int index)
    {
        var line = 1;
        for (var current = 0; current < index; current++)
        {
            if (content[current] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    private static string MaskCommentsAndStrings(string content)
    {
        var characters = content.ToCharArray();
        var inLineComment = false;
        var inBlockComment = false;
        var quote = '\0';
        var quoteLength = 1;
        var verbatim = false;

        for (var index = 0; index < characters.Length; index++)
        {
            var current = content[index];
            var next = index + 1 < content.Length ? content[index + 1] : '\0';

            if (inLineComment)
            {
                if (current == '\n')
                {
                    inLineComment = false;
                }
                else
                {
                    characters[index] = ' ';
                }

                continue;
            }

            if (inBlockComment)
            {
                if (current == '*' && next == '/')
                {
                    characters[index] = ' ';
                    characters[++index] = ' ';
                    inBlockComment = false;
                }
                else if (current != '\n')
                {
                    characters[index] = ' ';
                }

                continue;
            }

            if (quote != '\0')
            {
                if (current == quote)
                {
                    if (verbatim && next == quote)
                    {
                        characters[index] = ' ';
                        characters[++index] = ' ';
                        continue;
                    }

                    if (quoteLength == 3
                        && index + 2 < content.Length
                        && content[index + 1] == quote
                        && content[index + 2] == quote)
                    {
                        characters[index] = ' ';
                        characters[++index] = ' ';
                        characters[++index] = ' ';
                        quote = '\0';
                        continue;
                    }

                    if (quoteLength == 1)
                    {
                        quote = '\0';
                    }
                }
                else if (current == '\\' && !verbatim && index + 1 < content.Length)
                {
                    characters[index] = ' ';
                    if (content[index + 1] != '\n')
                    {
                        characters[++index] = ' ';
                    }

                    continue;
                }

                if (current != '\n')
                {
                    characters[index] = ' ';
                }

                continue;
            }

            if (current == '/' && next == '/')
            {
                characters[index] = ' ';
                characters[++index] = ' ';
                inLineComment = true;
            }
            else if (current == '/' && next == '*')
            {
                characters[index] = ' ';
                characters[++index] = ' ';
                inBlockComment = true;
            }
            else if (current is '"' or '\'' or '`')
            {
                quote = current;
                verbatim = current == '"' && index > 0 && content[index - 1] == '@';
                quoteLength = current == '"'
                    && index + 2 < content.Length
                    && content[index + 1] == '"'
                    && content[index + 2] == '"'
                    ? 3
                    : 1;
                for (var quoteIndex = 0; quoteIndex < quoteLength; quoteIndex++)
                {
                    if (content[index + quoteIndex] != '\n')
                    {
                        characters[index + quoteIndex] = ' ';
                    }
                }

                index += quoteLength - 1;
            }
        }

        return new string(characters);
    }

    private static string GetLanguage(string path)
    {
        if (IsMakefile(path))
        {
            return "Makefile";
        }

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".c" or ".h" => "C",
            ".cc" or ".cpp" or ".cxx" or ".hpp" or ".hh" or ".hxx" => "C++",
            ".cs" or ".razor" => "C#",
            ".js" or ".jsx" or ".mjs" or ".cjs" => "JavaScript",
            ".ts" or ".tsx" => "TypeScript",
            ".md" or ".markdown" => "Markdown",
            ".html" or ".htm" or ".xhtml" => "HTML",
            ".xml" or ".xaml" => "XML",
            ".json" => "JSON",
            ".css" or ".scss" => "CSS",
            ".py" => "Python",
            _ => "その他"
        };
    }

    private static bool IsMakefile(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("Makefile", StringComparison.OrdinalIgnoreCase)
            || name.Equals("GNUmakefile", StringComparison.OrdinalIgnoreCase)
            || name.Equals("makefile", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(path).Equals(".mk", StringComparison.OrdinalIgnoreCase);
    }
}
