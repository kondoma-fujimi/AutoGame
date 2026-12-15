using System.IO;
using System.Text;
using OpenCvSharp;

namespace AutoGameApprication.Automation.Vision;

/// <summary>MatchRect は一番よく一致した位置（基準解像度での座標）。一致を探せなかったときは null。</summary>
public sealed record ScreenScore(GameScreen Screen, double Score, double Threshold, string TemplateFile, Rect? MatchRect = null)
{
    public bool IsMatch => Score >= Threshold;
}

public sealed record ScreenClassification(
    GameScreen Screen,
    double Confidence,
    int CursorIndex,
    IReadOnlyList<ScreenScore> Scores)
{
    public string Describe()
    {
        var builder = new StringBuilder();
        builder.Append($"screen={Screen}, confidence={Confidence:F2}");
        if (CursorIndex >= 0)
        {
            builder.Append($", cursor={CursorIndex}");
        }

        builder.Append(", scores=[");
        builder.Append(string.Join(", ", Scores.Select(score => $"{score.Screen}:{score.Score:F2}")));
        builder.Append(']');
        return builder.ToString();
    }
}

/// <summary>
/// 画面上の固定のUI部品（メニュー見出し、ボタン案内など）をテンプレートマッチングで探し、
/// いま表示されている画面の種類を判定する。
/// </summary>
public sealed class TemplateVisionAnalyzer : IVisionAnalyzer, IDisposable
{
    private readonly ScreenTemplateCatalog _catalog;

    public TemplateVisionAnalyzer(ScreenTemplateCatalog catalog)
    {
        _catalog = catalog;
    }

    /// <summary>読み込んだテンプレート（Debug画面で判定枠を描くときに使う）。</summary>
    public ScreenTemplateCatalog Catalog => _catalog;

    public static TemplateVisionAnalyzer Load(string directory) => new(ScreenTemplateCatalog.Load(directory));

    /// <summary>実行フォルダーに VisionTemplates があれば読み込む。無ければ null。</summary>
    public static TemplateVisionAnalyzer? TryLoadDefault(out string? error)
    {
        error = null;
        string directory = ScreenTemplateCatalog.DefaultDirectory;
        if (!File.Exists(Path.Combine(directory, ScreenTemplateCatalog.DefinitionFileName)))
        {
            error = $"テンプレートフォルダーがありません: {directory}";
            return null;
        }

        try
        {
            return Load(directory);
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return null;
        }
    }

    public VisionResult Analyze(FramePacket frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (frame.Frame.Empty())
        {
            return VisionResult.Unknown(DateTimeOffset.UtcNow, "空のフレームです。");
        }

        ScreenClassification classification = Classify(frame.Frame);
        GameScreen screen = classification.Screen;
        return new VisionResult(
            DateTimeOffset.UtcNow,
            screen,
            IsPicnicOpen: screen == GameScreen.Picnic,
            IsBoxOpen: screen == GameScreen.Box,
            HasEggPower: false,
            IsEggHatched: false,
            IsShinyCandidate: false,
            EggCount: 0,
            Confidence: classification.Confidence,
            Diagnostic: classification.Describe(),
            CursorIndex: classification.CursorIndex);
    }

    /// <summary>BGRのキャプチャ画像から画面の種類を判定する。</summary>
    public ScreenClassification Classify(Mat bgrFrame)
    {
        using Mat normalized = Normalize(bgrFrame);
        using var gray = new Mat();
        switch (normalized.Channels())
        {
            case 1:
                normalized.CopyTo(gray);
                break;
            case 4:
                Cv2.CvtColor(normalized, gray, ColorConversionCodes.BGRA2GRAY);
                break;
            default:
                Cv2.CvtColor(normalized, gray, ColorConversionCodes.BGR2GRAY);
                break;
        }

        var scores = new List<ScreenScore>();
        LoadedScreen? best = null;
        double bestMargin = double.NegativeInfinity;
        double bestScore = 0;

        foreach (LoadedScreen screen in _catalog.Screens)
        {
            double screenScore = 0;
            string screenTemplate = "";
            Rect? screenRect = null;
            foreach (LoadedTemplate template in screen.Templates)
            {
                (double score, Rect? rect) = MatchTemplate(gray, template);
                if (score > screenScore || screenRect is null)
                {
                    screenScore = Math.Max(screenScore, score);
                    screenTemplate = template.Definition.File;
                    screenRect = rect;
                }
            }

            scores.Add(new ScreenScore(screen.Definition.Screen, screenScore, screen.Definition.Threshold, screenTemplate, screenRect));

            // しきい値をどれだけ上回ったかで比べる（画面ごとにしきい値が違ってもよいように）。
            double margin = screenScore - screen.Definition.Threshold;
            if (margin >= 0 && margin > bestMargin)
            {
                bestMargin = margin;
                best = screen;
                bestScore = screenScore;
            }
        }

        if (best is null)
        {
            return new ScreenClassification(GameScreen.Unknown, 0, -1, scores);
        }

        int cursor = best.Definition.Cursor is { } cursorDefinition
            ? DetectCursorIndex(normalized, cursorDefinition)
            : -1;
        return new ScreenClassification(best.Definition.Screen, bestScore, cursor, scores);
    }

    private Mat Normalize(Mat frame)
    {
        Size size = _catalog.BaseSize;
        var resized = new Mat();
        if (frame.Width == size.Width && frame.Height == size.Height)
        {
            frame.CopyTo(resized);
        }
        else
        {
            InterpolationFlags interpolation = frame.Width > size.Width ? InterpolationFlags.Area : InterpolationFlags.Linear;
            Cv2.Resize(frame, resized, size, 0, 0, interpolation);
        }

        return resized;
    }

    private static (double Score, Rect? Rect) MatchTemplate(Mat gray, LoadedTemplate template)
    {
        TemplateDefinition definition = template.Definition;
        Rect search = new Rect(
                definition.X - definition.Margin,
                definition.Y - definition.Margin,
                template.Image.Width + definition.Margin * 2,
                template.Image.Height + definition.Margin * 2)
            .Intersect(new Rect(0, 0, gray.Width, gray.Height));
        if (search.Width < template.Image.Width || search.Height < template.Image.Height)
        {
            return (0, null);
        }

        using var region = new Mat(gray, search);
        using var result = new Mat();
        Cv2.MatchTemplate(region, template.Image, result, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
        var matchRect = new Rect(search.X + location.X, search.Y + location.Y, template.Image.Width, template.Image.Height);
        return (double.IsFinite(max) ? max : 0, matchRect);
    }

    /// <summary>
    /// 選択中の項目は黄色いバーで表示されるので、範囲内の黄色い行の中心から項目番号（0始まり）を求める。
    /// 見つからなければ -1。
    /// </summary>
    public static int DetectCursorIndex(Mat normalizedBgr, CursorDefinition cursor)
    {
        Rect area = cursor.Rect.Intersect(new Rect(0, 0, normalizedBgr.Width, normalizedBgr.Height));
        if (normalizedBgr.Channels() != 3 || area.Width <= 0 || area.Height <= 0 || cursor.Count <= 0 || cursor.Pitch <= 0)
        {
            return -1;
        }

        using var region = new Mat(normalizedBgr, area);
        using var hsv = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(region, hsv, ColorConversionCodes.BGR2HSV);
        // SVのメニューの選択色（黄色）。H は OpenCV の 0〜180 表記。
        Cv2.InRange(hsv, new Scalar(18, 120, 150), new Scalar(38, 255, 255), mask);

        double weightedSum = 0;
        int rows = 0;
        int minPixels = (int)(area.Width * 0.4);
        for (int y = 0; y < mask.Rows; y++)
        {
            using Mat row = mask.Row(y);
            if (Cv2.CountNonZero(row) >= minPixels)
            {
                weightedSum += y;
                rows++;
            }
        }

        if (rows < 8)
        {
            return -1;
        }

        double centerY = area.Y + weightedSum / rows;
        int index = (int)Math.Round((centerY - cursor.FirstCenterY) / cursor.Pitch);
        return index >= 0 && index < cursor.Count ? index : -1;
    }

    public void Dispose() => _catalog.Dispose();
}
