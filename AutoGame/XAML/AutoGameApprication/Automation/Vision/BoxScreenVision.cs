using System.Text;
using OpenCvSharp;

namespace AutoGameApprication.Automation.Vision;

// ボックス画面（スカーレット・バイオレット）の判定。WPF に依存しないので VisionCheck からも使う。
// 座標はすべて 1280x720 に合わせたキャプチャ画像上の値（samples/SV/Box の画像で測った値）。

/// <summary>ボックス画面のどこにカーソルがあるか。</summary>
public enum BoxArea
{
    None,

    /// <summary>左の「てもち」の列（Row = 0〜5、手持ちの 1〜6 番目）。</summary>
    Party,

    /// <summary>ボックスのマス（Row = 0〜4、Column = 0〜5）。</summary>
    Box,

    /// <summary>ボックス名の欄（L/R の間）。</summary>
    Header
}

public readonly record struct BoxPosition(BoxArea Area, int Row, int Column)
{
    public static BoxPosition None => new(BoxArea.None, -1, -1);

    public static BoxPosition PartySlot(int index) => new(BoxArea.Party, index, -1);

    public static BoxPosition Cell(int row, int column) => new(BoxArea.Box, row, column);

    public static BoxPosition BoxHeader => new(BoxArea.Header, -1, -1);

    public bool IsValid => Area != BoxArea.None;

    public override string ToString() => Area switch
    {
        BoxArea.Party => $"手持ち{Row + 1}",
        BoxArea.Box => $"ボックス{Row + 1}段目{Column + 1}列目",
        BoxArea.Header => "ボックス名",
        _ => "不明"
    };
}

/// <summary>ボックス画面の位置と、カーソル・選択中のポケモンの判定。</summary>
/// <summary>ボックスの右上に出る性別。</summary>
public enum PokemonGender
{
    Unknown,
    Male,
    Female,
}

public static class BoxScreenVision
{
    public const int PartyCount = 6;
    public const int Rows = 5;
    public const int Columns = 6;

    private const int CellSize = 79;
    private const int CellPitch = 84;
    private const int GridLeft = 300;
    private const int GridTop = 132;
    private const int PartyLeft = 27;
    private const int PartyWidth = 240;

    /// <summary>ボックス名（「ボックス7」など）が表示される場所。</summary>
    public static readonly Rect BoxNameArea = new(437, 78, 280, 42);

    /// <summary>右上の黄色い帯の名前（ニックネーム）。</summary>
    public static readonly Rect NicknameArea = new(890, 4, 260, 46);

    /// <summary>右上の 2 行目（「No.316 ヨーギラス」やジャッジ表示のポケモン名）。</summary>
    public static readonly Rect SpeciesArea = new(840, 52, 300, 44);

    /// <summary>右の欄の「とくせい」の見出し（通常の表示のとき。ジャッジの表示では出ない）。</summary>
    public static readonly Rect AbilityLabelArea = new(840, 380, 120, 42);

    /// <summary>右の欄の特性の名前（「こんじょう」など）。</summary>
    public static readonly Rect AbilityArea = new(960, 380, 300, 42);

    /// <summary>色違いのマーク（キラキラ）が出る場所の既定値。実機の色違いの画像で合わせ直せるよう設定にも持つ。</summary>
    public static readonly Rect DefaultShinyMarkArea = new(1105, 55, 70, 40);

    /// <summary>ボックス名の欄全体（カーソルが当たると黄色くなる）。</summary>
    public static readonly Rect HeaderRect = new(385, 80, 330, 38);

    public static Rect PartyCell(int index) => new(PartyLeft, GridTop + CellPitch * index, PartyWidth, CellSize);

    public static Rect BoxCell(int row, int column) => new(GridLeft + CellPitch * column, GridTop + CellPitch * row, CellSize, CellSize);

    public static Rect CellRect(BoxPosition position) => position.Area switch
    {
        BoxArea.Party => PartyCell(position.Row),
        BoxArea.Box => BoxCell(position.Row, position.Column),
        BoxArea.Header => HeaderRect,
        _ => new Rect()
    };

    /// <summary>ポケモンの絵が出る場所。手持ちの欄は右側にだけ絵がある。</summary>
    public static Rect SpriteRect(BoxPosition position)
    {
        Rect cell = CellRect(position);
        return position.Area == BoxArea.Party
            ? new Rect(cell.X + cell.Width - 95, cell.Y, 95, cell.Height)
            : cell;
    }

    public static IEnumerable<BoxPosition> AllPositions()
    {
        for (int i = 0; i < PartyCount; i++)
        {
            yield return BoxPosition.PartySlot(i);
        }

        for (int row = 0; row < Rows; row++)
        {
            for (int column = 0; column < Columns; column++)
            {
                yield return BoxPosition.Cell(row, column);
            }
        }
    }

    /// <summary>1280x720 にそろえた BGR 画像を返す（呼び出し側で Dispose する）。</summary>
    public static Mat ToBase(Mat frame)
    {
        var resized = new Mat();
        if (frame.Width == 1280 && frame.Height == 720)
        {
            frame.CopyTo(resized);
        }
        else
        {
            Cv2.Resize(frame, resized, new Size(1280, 720), 0, 0,
                frame.Width > 1280 ? InterpolationFlags.Area : InterpolationFlags.Linear);
        }

        if (resized.Channels() == 4)
        {
            Cv2.CvtColor(resized, resized, ColorConversionCodes.BGRA2BGR);
        }

        return resized;
    }

    /// <summary>
    /// 選択中のマス・手持ちの欄は黄色になるので、一番黄色い欄をカーソルの位置とする。
    /// 黄色い欄が無ければ BoxPosition.None。
    /// </summary>
    public static BoxPosition DetectCursor(Mat baseBgr, out double score)
    {
        score = 0;
        if (baseBgr.Empty() || baseBgr.Channels() != 3)
        {
            return BoxPosition.None;
        }

        using var hsv = new Mat();
        using var yellow = new Mat();
        Cv2.CvtColor(baseBgr, hsv, ColorConversionCodes.BGR2HSV);
        // ボックスの選択色（黄色）。H は OpenCV の 0〜180 表記。メニューのカーソルと同じ範囲。
        Cv2.InRange(hsv, new Scalar(18, 120, 150), new Scalar(38, 255, 255), yellow);

        BoxPosition best = BoxPosition.None;
        foreach (BoxPosition position in AllPositions().Append(BoxPosition.BoxHeader))
        {
            Rect rect = CellRect(position);
            using var region = new Mat(yellow, rect);
            double ratio = Cv2.CountNonZero(region) / (double)(rect.Width * rect.Height);
            if (ratio > score)
            {
                score = ratio;
                best = position;
            }
        }

        // カーソルの三角やポケモンで隠れる分があるので、3 割ほど黄色ければ選択中とみなす。
        return score >= 0.3 ? best : BoxPosition.None;
    }

    /// <summary>
    /// ボックス名を正しく読める位置にカーソルがあるか。
    /// ボックス名の欄に当たっているときは黄色地と三角で文字が隠れ、1 段目のマスに当たっているときは
    /// ポケモン名の吹き出しがボックス名に重なるので読まない。
    /// </summary>
    public static bool CanReadBoxName(BoxPosition cursor) =>
        cursor.Area == BoxArea.Party || (cursor.Area == BoxArea.Box && cursor.Row >= 1);

    /// <summary>
    /// 欄にポケモン（タマゴを含む）がいそうか。欄の縁の色（背景）と違う色の画素の割合で調べる。
    /// 手持ちの欄は Lv. や名前の文字があるので、右側の絵の部分だけを見る。
    /// </summary>
    public static double OccupancyScore(Mat baseBgr, BoxPosition position)
    {
        Rect rect = SpriteRect(position).Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
        if (rect.Width < 8 || rect.Height < 8)
        {
            return 0;
        }

        bool highlighted = false;
        using (var whole = new Mat(baseBgr, rect))
        {
            if (YellowFraction(whole) >= 0.3)
            {
                // カーソルのあるマスは黄色地で、上に三角の印が出る。三角をポケモンと数えないよう、上の 4 割を除いて比べる。
                int top = rect.Height * 2 / 5;
                rect = new Rect(rect.X, rect.Y + top, rect.Width, rect.Height - top);
                highlighted = true;
            }
        }

        using var region = new Mat(baseBgr, rect);
        using Mat mask = ForegroundMask(region);
        if (!highlighted)
        {
            // 黄色地のマスは地の色が三角と同じ色なので、上の 4 割を除くだけにする。
            RemoveCursorTriangle(region, mask);
        }

        return Cv2.CountNonZero(mask) / (double)(rect.Width * rect.Height);
    }

    /// <summary>
    /// 空いた欄にカーソルがある時は、欄の地は黄色にならず、上の端から黄緑〜水色の三角の印だけが出る。
    /// 実機の画像（逃がした後の手持ち6）では、この三角だけで 0.10〜0.15 になり、ポケモンがいると数えていた。
    /// 三角の色（色相 25〜100、彩度 100 以上、明るさ 150 以上）の画素がまとまってあり、欄の上の端に触れている時だけ、
    /// その画素と周りの数画素を数えないようにする。
    /// </summary>
    private static void RemoveCursorTriangle(Mat region, Mat foreground)
    {
        using var hsv = new Mat();
        using var cursor = new Mat();
        Cv2.CvtColor(region, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(25, 100, 150), new Scalar(100, 255, 255), cursor);
        if (Cv2.CountNonZero(cursor) < 150)
        {
            return;
        }

        Rect box = Cv2.BoundingRect(cursor);
        if (box.Y > 12)
        {
            return;
        }

        using Mat kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(9, 9));
        Cv2.Dilate(cursor, cursor, kernel);
        foreground.SetTo(Scalar.All(0), cursor);
    }

    /// <summary>黄色（カーソルのマスの地の色）の画素の割合。</summary>
    private static double YellowFraction(Mat region)
    {
        using var hsv = new Mat();
        using var yellow = new Mat();
        Cv2.CvtColor(region, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(18, 120, 150), new Scalar(38, 255, 255), yellow);
        return Cv2.CountNonZero(yellow) / (double)(region.Width * region.Height);
    }

    /// <summary>
    /// 空の欄はほぼ背景色だけなので、この割合より多く背景と違う色があればポケモンがいるとみなす。
    /// 実機の画像では、空きは 0.013〜0.020、細いアイコン（クレッフィ・ヌメラ）は 0.038〜0.069（背景の色が時間で変わると下がる）、
    /// ほかのポケモンやタマゴは 0.06 以上だった。前の 0.06 では細いアイコンを空きと見間違えたので、その間の値にする。
    /// 緑色の小さいアイコン（フシギダネ）は、背景が青緑の時に 0.028 くらいまで下がり、0.028 では空きと見間違えた。
    /// </summary>
    public const double OccupiedThreshold = 0.024;

    public static bool IsOccupied(Mat baseBgr, BoxPosition position) => OccupancyScore(baseBgr, position) >= OccupiedThreshold;

    /// <summary>右上の名前の欄の右端にある性別のマーク（♂ は青、♀ は赤の丸）を探す範囲（1280x720 基準）。</summary>
    public static readonly Rect GenderMarkArea = new(1215, 6, 62, 44);

    /// <summary>右上の性別のマークの色から性別を読む。マークが無い・読めない時は Unknown。</summary>
    public static PokemonGender ReadGender(Mat baseBgr)
    {
        Rect area = GenderMarkArea.Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
        if (area.Width <= 0 || area.Height <= 0)
        {
            return PokemonGender.Unknown;
        }

        using var region = new Mat(baseBgr, area);
        using var hsv = new Mat();
        using var red1 = new Mat();
        using var red2 = new Mat();
        using var blue = new Mat();
        Cv2.CvtColor(region, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(0, 120, 120), new Scalar(10, 255, 255), red1);
        Cv2.InRange(hsv, new Scalar(165, 120, 120), new Scalar(180, 255, 255), red2);
        Cv2.InRange(hsv, new Scalar(95, 120, 120), new Scalar(130, 255, 255), blue);
        int redCount = Cv2.CountNonZero(red1) + Cv2.CountNonZero(red2);
        int blueCount = Cv2.CountNonZero(blue);
        const int minPixels = 60;
        if (redCount >= minPixels && redCount > blueCount * 3)
        {
            return PokemonGender.Female;
        }

        if (blueCount >= minPixels && blueCount > redCount * 3)
        {
            return PokemonGender.Male;
        }

        return PokemonGender.Unknown;
    }

    /// <summary>色違いのマーク（白いキラキラ）がありそうか。範囲の中の白い画素の割合。</summary>
    public static double ShinyMarkScore(Mat baseBgr, Rect area)
    {
        area = area.Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
        if (area.Width <= 0 || area.Height <= 0)
        {
            return 0;
        }

        using var region = new Mat(baseBgr, area);
        using var hsv = new Mat();
        using var white = new Mat();
        Cv2.CvtColor(region, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(0, 0, 200), new Scalar(180, 60, 255), white);
        return Cv2.CountNonZero(white) / (double)(area.Width * area.Height);
    }

    /// <summary>マスの中のアイコンを比べる範囲（縁の線を除く）。</summary>
    public static Rect IconRect(BoxPosition position)
    {
        Rect sprite = SpriteRect(position);
        return new Rect(sprite.X + 4, sprite.Y + 4, sprite.Width - 8, sprite.Height - 8);
    }

    /// <summary>
    /// アイコンの特徴（背景を除いた部分の色の分布と形）。見本の画像（ゲーム画面から切り出したアイコン）と
    /// ボックスのマスを比べて、似ている順に探すために使う。大きさが違っても比べられるよう、形は 32x32 にそろえる。
    /// 背景が取れない（ほぼ空の）ときは null。
    /// </summary>
    public static IconFeature? ExtractIcon(Mat image)
    {
        if (image.Empty() || image.Width < 8 || image.Height < 8)
        {
            return null;
        }

        using var bgr = new Mat();
        using var mask = new Mat();
        bool hasAlpha = false;
        if (image.Channels() == 4)
        {
            Cv2.CvtColor(image, bgr, ColorConversionCodes.BGRA2BGR);
            Mat[] channels = Cv2.Split(image);
            try
            {
                Cv2.MinMaxLoc(channels[3], out double minAlpha, out _);
                if (minAlpha < 128)
                {
                    Cv2.Threshold(channels[3], mask, 128, 255, ThresholdTypes.Binary);
                    hasAlpha = true;
                }
            }
            finally
            {
                foreach (Mat channel in channels)
                {
                    channel.Dispose();
                }
            }
        }
        else if (image.Channels() == 1)
        {
            Cv2.CvtColor(image, bgr, ColorConversionCodes.GRAY2BGR);
        }
        else
        {
            image.CopyTo(bgr);
        }

        if (!hasAlpha)
        {
            using Mat foreground = ForegroundMask(bgr);
            using Mat kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(2, 2));
            Cv2.MorphologyEx(foreground, mask, MorphTypes.Open, kernel);
        }

        if (!hasAlpha)
        {
            // 切り出した範囲にマスの縁の線が入っていても絵と間違えないよう、外周の数画素は使わない。
            int band = Math.Max(3, Math.Min(mask.Width, mask.Height) / 16);
            mask.Rectangle(new Rect(0, 0, mask.Width, mask.Height), Scalar.All(0), band * 2);
        }

        if (Cv2.CountNonZero(mask) < 30)
        {
            return null;
        }

        Rect bounds = Cv2.BoundingRect(mask);
        using var crop = new Mat(bgr, bounds);
        using var cropMask = new Mat(mask, bounds);
        using var hsv = new Mat();
        Cv2.CvtColor(crop, hsv, ColorConversionCodes.BGR2HSV);
        var histogram = new Mat();
        Cv2.CalcHist(new[] { hsv }, new[] { 0, 1 }, cropMask, histogram, 2, new[] { 18, 8 }, new[] { new Rangef(0, 180), new Rangef(0, 256) });
        Cv2.Normalize(histogram, histogram, 1, 0, NormTypes.L1);

        using var gray = new Mat();
        Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        using var graySmall = new Mat();
        using var maskSmall = new Mat();
        Cv2.Resize(gray, graySmall, new Size(32, 32), 0, 0, InterpolationFlags.Area);
        Cv2.Resize(cropMask, maskSmall, new Size(32, 32), 0, 0, InterpolationFlags.Nearest);
        var shape = new Mat(32, 32, MatType.CV_32FC1, Scalar.All(0));
        using (var grayFloat = new Mat())
        {
            graySmall.ConvertTo(grayFloat, MatType.CV_32FC1);
            grayFloat.CopyTo(shape, maskSmall);
        }

        return new IconFeature(histogram, shape, bounds.Width / (double)bounds.Height);
    }

    /// <summary>2 つのアイコンの似ている度合い（0〜1）。色の分布・形・縦横比を合わせた値。</summary>
    public static double IconSimilarity(IconFeature a, IconFeature b)
    {
        double color = 1 - Cv2.CompareHist(a.Histogram, b.Histogram, HistCompMethods.Bhattacharyya);
        using var result = new Mat();
        Cv2.MatchTemplate(a.Shape, b.Shape, result, TemplateMatchModes.CCoeffNormed);
        double shape = result.At<float>(0, 0);
        if (!double.IsFinite(shape))
        {
            shape = 0;
        }

        double aspect = Math.Min(a.Aspect, b.Aspect) / Math.Max(a.Aspect, b.Aspect);
        return Math.Clamp(0.5 * color + 0.3 * Math.Max(0, shape) + 0.2 * aspect, 0, 1);
    }

    /// <summary>マスのアイコンと見本の似ている度合い。マスが空なら 0。</summary>
    public static double IconSimilarity(Mat baseBgr, BoxPosition position, IconFeature reference)
    {
        Rect rect = IconRect(position).Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
        if (rect.Width < 8 || rect.Height < 8)
        {
            return 0;
        }

        using var region = new Mat(baseBgr, rect);
        using IconFeature? feature = ExtractIcon(region);
        return feature is null ? 0 : IconSimilarity(reference, feature);
    }

    private static Mat ForegroundMask(Mat regionBgr)
    {
        // 縁の 3 画素の中央値を背景色とする（選択中の黄色・通常の青緑のどちらでも使える）。
        var border = new List<Vec3b>();
        int width = regionBgr.Width;
        int height = regionBgr.Height;
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < 3; y++)
            {
                border.Add(regionBgr.At<Vec3b>(y, x));
                border.Add(regionBgr.At<Vec3b>(height - 1 - y, x));
            }
        }

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < 3; x++)
            {
                border.Add(regionBgr.At<Vec3b>(y, x));
                border.Add(regionBgr.At<Vec3b>(y, width - 1 - x));
            }
        }

        byte Median(Func<Vec3b, byte> channel)
        {
            byte[] values = border.Select(channel).OrderBy(value => value).ToArray();
            return values[values.Length / 2];
        }

        var background = new Scalar(Median(v => v.Item0), Median(v => v.Item1), Median(v => v.Item2));
        using var difference = new Mat();
        Cv2.Absdiff(regionBgr, background, difference);
        using var gray = new Mat();
        Cv2.CvtColor(difference, gray, ColorConversionCodes.BGR2GRAY);
        var mask = new Mat();
        Cv2.Threshold(gray, mask, 28, 255, ThresholdTypes.Binary);
        return mask;
    }
}

/// <summary>アイコンの特徴（BoxScreenVision.ExtractIcon で作る）。</summary>
public sealed class IconFeature : IDisposable
{
    public IconFeature(Mat histogram, Mat shape, double aspect)
    {
        Histogram = histogram;
        Shape = shape;
        Aspect = aspect;
    }

    public Mat Histogram { get; }
    public Mat Shape { get; }
    public double Aspect { get; }

    public void Dispose()
    {
        Histogram.Dispose();
        Shape.Dispose();
    }
}

/// <summary>ボックスの右上の名前の文字から見分けたポケモンの言語（国際孵化の判定に使う）。</summary>
public enum NameLanguage
{
    Unknown,
    Japanese,
    /// <summary>アルファベット（英語・フランス語・ドイツ語・イタリア語・スペイン語。文字だけでは見分けない）。</summary>
    Latin,
    Korean,
    Chinese
}

/// <summary>文字認識で読んだ名前と、指定したポケモン名を比べる。</summary>
public static class PokemonNameMatcher
{
    /// <summary>
    /// 名前の文字の種類から言語を見分ける。かながあれば日本語、ハングルなら韓国語、アルファベットならアルファベットの言語、
    /// 漢字だけなら中国語。外国のポケモンはニックネームの欄に、その国の言葉のポケモン名が出る（例: Foongus）。
    /// </summary>
    public static NameLanguage LanguageOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return NameLanguage.Unknown;
        }

        int kana = 0, hangul = 0, han = 0, latin = 0;
        foreach (char c in text.Normalize(NormalizationForm.FormKC))
        {
            if (c is >= '\u3041' and <= '\u30FF' || c is >= '\uFF66' and <= '\uFF9F')
            {
                kana++;
            }
            else if (c is >= '\uAC00' and <= '\uD7AF' || c is >= '\u1100' and <= '\u11FF' || c is >= '\u3130' and <= '\u318F')
            {
                hangul++;
            }
            else if (c is >= '\u4E00' and <= '\u9FFF')
            {
                han++;
            }
            else if (c is >= 'A' and <= 'Z' || c is >= 'a' and <= 'z' || c is >= '\u00C0' and <= '\u024F')
            {
                latin++;
            }
        }

        if (kana > 0)
        {
            return NameLanguage.Japanese;
        }

        if (hangul > 0)
        {
            return NameLanguage.Korean;
        }

        if (latin >= 2)
        {
            return NameLanguage.Latin;
        }

        return han > 0 ? NameLanguage.Chinese : NameLanguage.Unknown;
    }

    public static string DisplayLanguage(NameLanguage language) => language switch
    {
        NameLanguage.Japanese => "日本語",
        NameLanguage.Latin => "アルファベットの言語（英語など）",
        NameLanguage.Korean => "韓国語",
        NameLanguage.Chinese => "中国語",
        _ => "言語不明"
    };

    /// <summary>
    /// アルファベットの名前（英語名など）と比べる。大文字・小文字やアクセントは区別せず、
    /// 文字認識の読み違い（0 と o、1 と l など）を 1 文字まで許す（5 文字以上の名前）。
    /// </summary>
    public static bool MatchesLatin(string? recognized, string? name)
    {
        string text = LatinKey(recognized);
        string target = LatinKey(name);
        if (target.Length < 3 || text.Length == 0)
        {
            return false;
        }

        if (text.Contains(target, StringComparison.Ordinal))
        {
            return true;
        }

        int allowed = target.Length >= 5 ? 1 : 0;
        return allowed > 0 && Math.Abs(text.Length - target.Length) <= allowed && Distance(text, target) <= allowed;
    }

    private static string LatinKey(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (char c in text.Normalize(NormalizationForm.FormKD).ToLowerInvariant())
        {
            char mapped = c switch { '0' => 'o', '1' => 'l', '|' => 'l', _ => c };
            if (mapped is >= 'a' and <= 'z')
            {
                builder.Append(mapped);
            }
        }

        return builder.ToString();
    }

    /// <summary>比べやすい形にする（空白を除き、全角・半角とひらがな・カタカナをそろえる）。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string normalized = text.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            if (char.IsWhiteSpace(c) || c is '♂' or '♀' or '・' or '.' or '。' or '、')
            {
                continue;
            }

            // ひらがなをカタカナに（文字認識がひらがなで返すことがある）。
            builder.Append(c is >= 'ぁ' and <= 'ゖ' ? (char)(c + 0x60) : c);
        }

        // 長音の誤認識（ー と 一 など）をそろえる。
        return builder.ToString().Replace('一', 'ー').Replace('-', 'ー').Replace('—', 'ー').Replace('－', 'ー');
    }

    /// <summary>
    /// 読んだ文字の中に名前が含まれていれば一致。文字認識の 1 文字違いは、4 文字以上の名前なら許す。
    /// </summary>
    public static bool Matches(string? recognized, string? name) =>
        MatchesCore(Normalize(recognized), Normalize(name)) ||
        // ひらがな・カタカナの形の似た文字の読み違い（ちゃんぴおんず → ちゃんぴあんず など）は、そろえてからもう一度比べる。
        MatchesCore(Loose(recognized), Loose(name));

    private static bool MatchesCore(string text, string target)
    {
        if (target.Length == 0 || text.Length == 0)
        {
            return false;
        }

        if (text.Contains(target, StringComparison.Ordinal))
        {
            return true;
        }

        int allowed = target.Length >= 4 ? 1 : 0;
        if (allowed == 0)
        {
            return false;
        }

        // 同じくらいの長さの部分文字列と比べる。
        for (int length = Math.Max(1, target.Length - 1); length <= target.Length + 1; length++)
        {
            for (int start = 0; start + length <= text.Length; start++)
            {
                if (Distance(text.Substring(start, length), target) <= allowed)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 読んだボックス名が、ボックス名の一覧の何番目か（0 始まり）。「ボックス1」と「ボックス11」を取り違えないよう、
    /// 文字全体が一致するものを優先し、無ければ 1 文字違いで 1 つに決まるときだけ返す。決まらなければ -1。
    /// </summary>
    public static int FindBoxIndex(string? recognized, IReadOnlyList<string> boxNames)
    {
        // ひらがなとカタカナだけが違う名前（ちゃんぴおんず と チャンピオンズ など）のボックスがあるので、
        // まずはかなをそろえずに、文字がそのまま同じボックスを探す。
        string exact = Exact(recognized);
        if (exact.Length > 0)
        {
            var same = Enumerable.Range(0, boxNames.Count).Where(i => Exact(boxNames[i]) == exact).ToList();
            if (same.Count == 1)
            {
                return same[0];
            }
        }

        int index = FindBoxIndexCore(Normalize(recognized), boxNames, Normalize);
        // 濁点・小さい文字の読み違い（ボックス → ホッワス など）は、濁点と小さい文字をそろえてもう一度比べる。
        return index >= 0 ? index : FindBoxIndexCore(Loose(recognized), boxNames, Loose);
    }

    /// <summary>全角・半角と空白だけをそろえる（ひらがな・カタカナはそろえない）。</summary>
    private static string Exact(string? text) =>
        string.IsNullOrEmpty(text)
            ? string.Empty
            : new string(text.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)).ToArray());

    /// <summary>2 つのボックス名が、かなや読み違いをそろえると同じ名前になるか（読んだ名前だけでは区別できない）。</summary>
    public static bool SameBoxName(string a, string b) =>
        Normalize(a) == Normalize(b) || Loose(a) == Loose(b);

    /// <summary>
    /// 濁点・半濁点を外し、小さい文字を大きい文字に、形の似た文字（あ/お、シ/ツ、ソ/ン など）を 1 つにそろえる（読み違いを許すための比較用）。
    /// </summary>
    public static string Loose(string? text)
    {
        string decomposed = Normalize(text).Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (c is '\u3099' or '\u309A')
            {
                continue;
            }

            builder.Append(c switch
            {
                'ァ' => 'ア', 'ィ' => 'イ', 'ゥ' => 'ウ', 'ェ' => 'エ', 'ォ' => 'オ',
                'ッ' => 'シ', 'ャ' => 'ヤ', 'ュ' => 'ユ', 'ョ' => 'ヨ', 'ヮ' => 'レ',
                // 文字認識で取り違えやすい形の似た文字（ひらがなで読み違えたものもカタカナにそろえてある）。
                'オ' => 'ア', 'メ' => 'ヌ', 'ネ' => 'レ', 'ワ' => 'レ', 'ロ' => 'ル', 'ホ' => 'ハ',
                'サ' => 'キ', 'リ' => 'イ', 'ツ' => 'シ', 'ン' => 'ソ',
                _ => c
            });
        }

        return builder.ToString();
    }

    private static int FindBoxIndexCore(string text, IReadOnlyList<string> boxNames, Func<string?, string> normalize)
    {
        if (text.Length == 0)
        {
            return -1;
        }

        for (int i = 0; i < boxNames.Count; i++)
        {
            if (normalize(boxNames[i]) == text)
            {
                return i;
            }
        }

        int found = -1;
        for (int i = 0; i < boxNames.Count; i++)
        {
            string name = normalize(boxNames[i]);
            if (name.Length >= 3 && Distance(name, text) <= 1)
            {
                if (found >= 0)
                {
                    return -1;
                }

                found = i;
            }
        }

        return found;
    }

    /// <summary>2 つの文字列の編集距離（1 文字の追加・削除・置き換えの回数）。</summary>
    public static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    /// <summary>ログ用に、読んだ文字をそのまま見やすくする。</summary>
    public static string Display(string? text) => string.IsNullOrWhiteSpace(text) ? "（読めず）" : text.Trim();
}
