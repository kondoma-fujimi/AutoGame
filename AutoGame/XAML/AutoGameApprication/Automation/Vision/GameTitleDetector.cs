using System.IO;
using AutoGameApprication.Controller;
using OpenCvSharp;

namespace AutoGameApprication.Automation.Vision;

/// <summary>判定結果。Source は "タイトル画面" か "HOMEアイコン"。</summary>
public sealed record GameTitleDetection(GameControllerProfile Profile, double Score, string Source, string TemplateFile);

/// <summary>Debug画面用：しきい値に関係なく求めた一致度。</summary>
public sealed record GameTitleScore(GameControllerProfile Profile, double Score, double Threshold, string Source, string TemplateFile)
{
    public bool IsMatch => Score >= Threshold;
}

/// <summary>
/// キャプチャ映像に映っている画面が、どのゲームタイトルのものかを判定する。
/// 各タイトルの JSON（GameTitles/*.json）の detection に書かれた
/// タイトル画面のロゴと、HOME メニュー左端（起動中のソフト）のアイコンをテンプレートマッチングで探す。
/// 判定できるのはタイトル画面か HOME メニューが映っているときだけで、ゲーム中の画面では何も返さない。
/// </summary>
public sealed class GameTitleDetector : IDisposable
{
    // 判定は 1280x720 基準の半分（640x360）のグレースケールで行う（処理を軽くするため）。
    private const int BaseWidth = 1280;
    private const int BaseHeight = 720;
    private const double WorkScale = 0.5;

    // HOME メニューのアイコンの一辺（1280x720 基準）として探す範囲。
    // Switch / Switch 2 や選択中かどうかで大きさが変わるため幅を持たせる。
    private const int MinIconSize = 90;
    private const int MaxIconSize = 260;
    private const double IconScaleStep = 1.12;

    // HOME メニューの一番左の枠（起動中・最後に遊んだソフト）を探す範囲（1280x720 基準）。
    // 右に並ぶほかのソフトのアイコンは、起動中のソフトではないので見ない
    // （前は列全体で一番左に一致したものを採っていたため、起動中のアイコンが「プレイ中」の表示で隠れて点が下がると、
    //  右にあるシールドのアイコンを起動中と取り違えていた）。
    private static readonly Rect HomeIconArea = new(80, 170, 310, 310);

    // 起動中のアイコンは下の方に「プレイ中」とユーザーの絵が重なるので、見本は上のこの割合だけで比べる。
    private const double IconTopRatio = 0.6;

    public const double DefaultTitleScreenThreshold = 0.70;
    public const double DefaultHomeIconThreshold = 0.78;

    private readonly List<LoadedTitleScreen> _titleScreens = new();
    private readonly List<LoadedHomeIcon> _homeIcons = new();

    public double TitleScreenThreshold { get; set; } = DefaultTitleScreenThreshold;
    public double HomeIconThreshold { get; set; } = DefaultHomeIconThreshold;

    public bool HasTemplates => _titleScreens.Count > 0 || _homeIcons.Count > 0;

    public static GameTitleDetector Load(IEnumerable<GameControllerProfile> profiles, string directory)
    {
        var detector = new GameTitleDetector();
        foreach (GameControllerProfile profile in profiles)
        {
            TitleDetectionSettings? detection = profile.Detection;
            if (detection is null)
            {
                continue;
            }

            foreach (TitleScreenTemplate template in detection.TitleScreens ?? new List<TitleScreenTemplate>())
            {
                Mat? image = LoadGray(directory, template.File, WorkScale);
                if (image is not null)
                {
                    detector._titleScreens.Add(new LoadedTitleScreen(profile, template, image));
                }
            }

            foreach (string file in detection.HomeIcons ?? new List<string>())
            {
                Mat? image = LoadGray(directory, file, 1.0);
                if (image is not null)
                {
                    detector._homeIcons.Add(new LoadedHomeIcon(profile, file, CreateIconScales(image)));
                    image.Dispose();
                }
            }
        }

        return detector;
    }

    /// <summary>実行フォルダーの GameTitles から読み込む。</summary>
    public static GameTitleDetector LoadDefault() => Load(GameTitleCatalog.Profiles, GameTitleCatalog.DirectoryPath);

    /// <summary>
    /// フレーム（BGR、大きさは自由）に映っているタイトルを返す。分からなければ null。
    /// UI スレッド以外から呼んでよい。
    /// </summary>
    public GameTitleDetection? Detect(Mat frame)
    {
        if (frame.Empty() || !HasTemplates)
        {
            return null;
        }

        using Mat gray = Normalize(frame);
        GameTitleDetection? best = null;

        foreach (LoadedTitleScreen titleScreen in _titleScreens)
        {
            double score = MatchTitleScreen(gray, titleScreen);
            if (score >= TitleScreenThreshold && (best is null || score > best.Score))
            {
                best = new GameTitleDetection(titleScreen.Profile, score, "タイトル画面", titleScreen.Template.File);
            }
        }

        if (best is not null)
        {
            return best;
        }

        // 「プレイ中」の表示が無ければ、一番左の枠は起動中のソフトではない（ソフトが起動していない時や、
        // カーソルを右へ動かして列が流れた時）。ほかのソフトを起動中と取り違えないよう、決めない。
        if (!HasPlayingBadge(gray))
        {
            return null;
        }

        // 一番左の枠のアイコンと一番よく一致したものを、起動中のソフトとみなす。
        foreach (LoadedHomeIcon icon in _homeIcons)
        {
            (double score, _) = MatchHomeIcon(gray, icon);
            if (score >= HomeIconThreshold && (best is null || score > best.Score))
            {
                best = new GameTitleDetection(icon.Profile, score, "HOMEアイコン", icon.File);
            }
        }

        return best;
    }

    /// <summary>
    /// しきい値に関係なく、すべてのテンプレートの一致度を返す（Debug画面用）。
    /// タイトル画面のロゴと HOME アイコンそれぞれについて、テンプレートごとに 1 件ずつ。
    /// </summary>
    public IReadOnlyList<GameTitleScore> ScoreAll(Mat frame)
    {
        var scores = new List<GameTitleScore>();
        if (frame.Empty() || !HasTemplates)
        {
            return scores;
        }

        using Mat gray = Normalize(frame);
        foreach (LoadedTitleScreen titleScreen in _titleScreens)
        {
            double score = MatchTitleScreen(gray, titleScreen);
            scores.Add(new GameTitleScore(titleScreen.Profile, score, TitleScreenThreshold, "タイトル画面", titleScreen.Template.File));
        }

        foreach (LoadedHomeIcon icon in _homeIcons)
        {
            (double score, _) = MatchHomeIcon(gray, icon);
            scores.Add(new GameTitleScore(icon.Profile, score, HomeIconThreshold, "HOMEアイコン", icon.File));
        }

        return scores;
    }

    private static Mat Normalize(Mat frame)
    {
        var size = new Size((int)(BaseWidth * WorkScale), (int)(BaseHeight * WorkScale));
        using var resized = new Mat();
        Cv2.Resize(frame, resized, size, 0, 0, InterpolationFlags.Area);
        var gray = new Mat();
        if (resized.Channels() == 1)
        {
            resized.CopyTo(gray);
        }
        else
        {
            Cv2.CvtColor(resized, gray, resized.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        }

        return gray;
    }

    private static double MatchTitleScreen(Mat gray, LoadedTitleScreen titleScreen)
    {
        TitleScreenTemplate template = titleScreen.Template;
        int margin = (int)(template.Margin * WorkScale);
        Rect search = new Rect(
                (int)(template.X * WorkScale) - margin,
                (int)(template.Y * WorkScale) - margin,
                titleScreen.Image.Width + margin * 2,
                titleScreen.Image.Height + margin * 2)
            .Intersect(new Rect(0, 0, gray.Width, gray.Height));
        return Match(gray, search, titleScreen.Image);
    }

    // 一番左の枠の下に重なる「プレイ中」の黒い札（1280x720 基準）。
    private static readonly Rect PlayingBadgeArea = new(190, 395, 150, 40);

    /// <summary>一番左の枠に「プレイ中」の黒い札（暗い地に白い文字）が重なっているか。</summary>
    private static bool HasPlayingBadge(Mat gray)
    {
        var area = new Rect(
                (int)(PlayingBadgeArea.X * WorkScale),
                (int)(PlayingBadgeArea.Y * WorkScale),
                (int)(PlayingBadgeArea.Width * WorkScale),
                (int)(PlayingBadgeArea.Height * WorkScale))
            .Intersect(new Rect(0, 0, gray.Width, gray.Height));
        if (area.Width <= 0 || area.Height <= 0)
        {
            return false;
        }

        using var region = new Mat(gray, area);
        using var dark = new Mat();
        using var bright = new Mat();
        Cv2.Threshold(region, dark, 70, 255, ThresholdTypes.BinaryInv);
        Cv2.Threshold(region, bright, 160, 255, ThresholdTypes.Binary);
        double total = area.Width * area.Height;
        double darkRatio = Cv2.CountNonZero(dark) / total;
        double brightRatio = Cv2.CountNonZero(bright) / total;
        return darkRatio >= 0.6 && brightRatio >= 0.01;
    }

    /// <summary>一番よく一致した大きさでのスコアと、その左端の X 座標を返す。</summary>
    private static (double Score, int X) MatchHomeIcon(Mat gray, LoadedHomeIcon icon)
    {
        var area = new Rect(
                (int)(HomeIconArea.X * WorkScale),
                (int)(HomeIconArea.Y * WorkScale),
                (int)(HomeIconArea.Width * WorkScale),
                (int)(HomeIconArea.Height * WorkScale))
            .Intersect(new Rect(0, 0, gray.Width, gray.Height));
        double bestScore = 0;
        int bestX = int.MaxValue;
        foreach (Mat scaled in icon.Scales)
        {
            (double score, Point location) = MatchWithLocation(gray, area, scaled);
            if (score > bestScore)
            {
                bestScore = score;
                bestX = area.X + location.X;
            }
        }

        return (bestScore, bestX);
    }

    private static double Match(Mat gray, Rect search, Mat template) => MatchWithLocation(gray, search, template).Score;

    private static (double Score, Point Location) MatchWithLocation(Mat gray, Rect search, Mat template)
    {
        if (search.Width < template.Width || search.Height < template.Height)
        {
            return (0, default);
        }

        using var region = new Mat(gray, search);
        using var result = new Mat();
        Cv2.MatchTemplate(region, template, result, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
        return (double.IsFinite(max) ? max : 0, location);
    }

    private static List<Mat> CreateIconScales(Mat icon)
    {
        var scales = new List<Mat>();
        for (double size = MinIconSize; size <= MaxIconSize; size *= IconScaleStep)
        {
            int side = Math.Max(8, (int)Math.Round(size * WorkScale));
            var scaled = new Mat();
            Cv2.Resize(icon, scaled, new Size(side, side), 0, 0, side < icon.Width ? InterpolationFlags.Area : InterpolationFlags.Linear);
            int height = Math.Max(8, (int)Math.Round(side * IconTopRatio));
            using (scaled)
            {
                scales.Add(new Mat(scaled, new Rect(0, 0, side, height)).Clone());
            }
        }

        return scales;
    }

    private static Mat? LoadGray(string directory, string file, double scale)
    {
        string path = Path.Combine(directory, file);
        if (!File.Exists(path))
        {
            AppLog.Write($"タイトル判定用の画像が見つかりません: {path}");
            return null;
        }

        Mat image = Cv2.ImRead(path, ImreadModes.Grayscale);
        if (image.Empty())
        {
            image.Dispose();
            AppLog.Write($"タイトル判定用の画像を読み込めませんでした: {path}");
            return null;
        }

        if (Math.Abs(scale - 1.0) < 0.001)
        {
            return image;
        }

        var resized = new Mat();
        Cv2.Resize(image, resized, new Size(), scale, scale, InterpolationFlags.Area);
        image.Dispose();
        return resized;
    }

    public void Dispose()
    {
        foreach (LoadedTitleScreen titleScreen in _titleScreens)
        {
            titleScreen.Image.Dispose();
        }

        foreach (LoadedHomeIcon icon in _homeIcons)
        {
            foreach (Mat scaled in icon.Scales)
            {
                scaled.Dispose();
            }
        }

        _titleScreens.Clear();
        _homeIcons.Clear();
    }

    private sealed record LoadedTitleScreen(GameControllerProfile Profile, TitleScreenTemplate Template, Mat Image);

    private sealed record LoadedHomeIcon(GameControllerProfile Profile, string File, List<Mat> Scales);
}
