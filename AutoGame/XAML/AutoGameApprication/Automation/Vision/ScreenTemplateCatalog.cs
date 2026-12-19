using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace AutoGameApprication.Automation.Vision;

// VisionTemplates/templates.json の内容。
// 座標はすべて基準解像度（既定 1280x720）での値。キャプチャ画像は判定前にこの解像度へ縮小・拡大する。

public sealed class ScreenTemplateFile
{
    public int BaseWidth { get; set; } = 1280;
    public int BaseHeight { get; set; } = 720;
    public List<ScreenDefinition> Screens { get; set; } = new();
}

public sealed class ScreenDefinition
{
    public GameScreen Screen { get; set; }

    // テンプレートとの一致度（0〜1）がこの値以上なら、その画面だと判定する。
    public double Threshold { get; set; } = 0.8;

    // どれか1つが一致すればその画面とみなす。
    public List<TemplateDefinition> Templates { get; set; } = new();

    // 黄色い選択バーから「何番目の項目にカーソルがあるか」を求める範囲。不要なら省略。
    public CursorDefinition? Cursor { get; set; }
}

public sealed class TemplateDefinition
{
    public string File { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    // キャプチャのずれを吸収するため、テンプレート位置の周囲この画素数まで探す。
    public int Margin { get; set; } = 16;

    public Rect Rect => new(X, Y, Width, Height);
}

public sealed class CursorDefinition
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    // 1番目の項目の中心のY座標と、項目同士の間隔。
    public double FirstCenterY { get; set; }
    public double Pitch { get; set; }
    public int Count { get; set; }

    public Rect Rect => new(X, Y, Width, Height);
}

public sealed class LoadedTemplate : IDisposable
{
    public LoadedTemplate(TemplateDefinition definition, Mat image)
    {
        Definition = definition;
        Image = image;
    }

    public TemplateDefinition Definition { get; }
    public Mat Image { get; }

    public void Dispose() => Image.Dispose();
}

public sealed class LoadedScreen : IDisposable
{
    public LoadedScreen(ScreenDefinition definition, IReadOnlyList<LoadedTemplate> templates)
    {
        Definition = definition;
        Templates = templates;
    }

    public ScreenDefinition Definition { get; }
    public IReadOnlyList<LoadedTemplate> Templates { get; }

    public void Dispose()
    {
        foreach (LoadedTemplate template in Templates)
        {
            template.Dispose();
        }
    }
}

public sealed class ScreenTemplateCatalog : IDisposable
{
    public const string DefinitionFileName = "templates.json";
    public const string DefaultDirectoryName = "VisionTemplates";

    /// <summary>VisionTemplates の中のゲームごとのフォルダー名（今はスカーレット・バイオレットのみ）。</summary>
    public const string DefaultGameFolderName = "SV";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private ScreenTemplateCatalog(Size baseSize, IReadOnlyList<LoadedScreen> screens)
    {
        BaseSize = baseSize;
        Screens = screens;
    }

    public Size BaseSize { get; }
    public IReadOnlyList<LoadedScreen> Screens { get; }

    /// <summary>実行フォルダーの VisionTemplates/SV。</summary>
    public static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, DefaultDirectoryName, DefaultGameFolderName);

    public static ScreenTemplateCatalog Load(string directory)
    {
        string definitionPath = Path.Combine(directory, DefinitionFileName);
        if (!File.Exists(definitionPath))
        {
            throw new FileNotFoundException($"テンプレート定義が見つかりません: {definitionPath}", definitionPath);
        }

        ScreenTemplateFile file = JsonSerializer.Deserialize<ScreenTemplateFile>(File.ReadAllText(definitionPath), JsonOptions)
            ?? throw new InvalidDataException($"テンプレート定義を読み込めません: {definitionPath}");

        var screens = new List<LoadedScreen>();
        try
        {
            foreach (ScreenDefinition screen in file.Screens)
            {
                var templates = new List<LoadedTemplate>();
                screens.Add(new LoadedScreen(screen, templates));
                foreach (TemplateDefinition template in screen.Templates)
                {
                    string imagePath = Path.Combine(directory, template.File);
                    Mat image = Cv2.ImRead(imagePath, ImreadModes.Grayscale);
                    if (image.Empty())
                    {
                        image.Dispose();
                        throw new InvalidDataException($"テンプレート画像を読み込めません: {imagePath}");
                    }

                    if (image.Width != template.Width || image.Height != template.Height)
                    {
                        // 定義のサイズを画像に合わせる（画像を差し替えたときに定義の修正漏れがあっても動くように）。
                        template.Width = image.Width;
                        template.Height = image.Height;
                    }

                    templates.Add(new LoadedTemplate(template, image));
                }
            }
        }
        catch
        {
            foreach (LoadedScreen screen in screens)
            {
                screen.Dispose();
            }

            throw;
        }

        return new ScreenTemplateCatalog(new Size(file.BaseWidth, file.BaseHeight), screens);
    }

    public void Dispose()
    {
        foreach (LoadedScreen screen in Screens)
        {
            screen.Dispose();
        }
    }
}
