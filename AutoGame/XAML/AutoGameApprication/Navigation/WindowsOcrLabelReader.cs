using OpenCvSharp;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace AutoGameApprication.Navigation
{
    /// <summary>
    /// Windows の文字認識（Windows.Media.Ocr、日本語）で、マップ画面のエリア名・町の名前を読む。
    /// 日本語の文字認識が入っていないときは IsAvailable が false になり、文字では確かめずに進む
    /// （Windows の設定 → 時刻と言語 → 言語 → 日本語 → オプション で「光学式文字認識」を入れられる）。
    /// </summary>
    public sealed class WindowsOcrLabelReader : IMapLabelReader
    {
        // 文字が小さいので、この倍率に拡大してから読む（2 倍では濁点・半濁点をよく取り違えたので 3 倍）。
        private const double UpScale = 3.0;

        private static readonly Lazy<WindowsOcrLabelReader> SharedInstance = new(() => new WindowsOcrLabelReader());

        private readonly OcrEngine? _engine;
        private readonly object _lock = new();

        private WindowsOcrLabelReader()
        {
            try
            {
                var japanese = new Windows.Globalization.Language("ja");
                _engine = OcrEngine.IsLanguageSupported(japanese)
                    ? OcrEngine.TryCreateFromLanguage(japanese)
                    : OcrEngine.TryCreateFromUserProfileLanguages();
                if (_engine is not null && !_engine.RecognizerLanguage.LanguageTag.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
                {
                    AppLog.Write($"文字認識: 日本語が無いので {_engine.RecognizerLanguage.LanguageTag} で読みます（地名は読めないことがあります）。");
                }
            }
            catch (Exception exception)
            {
                AppLog.Write($"文字認識を使えません: {exception.Message}");
                _engine = null;
            }
        }

        /// <summary>アプリ全体で 1 つ使い回す。</summary>
        public static WindowsOcrLabelReader Shared => SharedInstance.Value;

        public bool IsAvailable => _engine is not null;

        public IReadOnlyList<MapLabel> Read(Mat baseBgr, Rect area)
        {
            if (_engine is null)
            {
                return Array.Empty<MapLabel>();
            }

            area = area.Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
            using var region = new Mat(baseBgr, area);
            using var large = new Mat();
            Cv2.Resize(region, large, new Size(), UpScale, UpScale, InterpolationFlags.Cubic);

            // 地名は白っぽい文字なので、そのままの画像と、明るさを反転した画像の両方で読む。
            using var gray = new Mat();
            Cv2.CvtColor(large, gray, ColorConversionCodes.BGR2GRAY);
            using var inverted = new Mat();
            Cv2.BitwiseNot(gray, inverted);
            // 白黒にはっきり分けた画像（文字の縁のにじみで「ブ」と「プ」、「ル」と「レ」を取り違えにくくする）。
            using var binary = new Mat();
            Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
            using var binaryInverted = new Mat();
            Cv2.BitwiseNot(binary, binaryInverted);

            var labels = new List<MapLabel>();
            lock (_lock)
            {
                foreach (Mat image in new[] { large, inverted, binary, binaryInverted })
                {
                    foreach (MapLabel label in Recognize(image, area))
                    {
                        if (!labels.Any(other => other.Text == label.Text && Math.Abs(other.Center.X - label.Center.X) < 20 && Math.Abs(other.Center.Y - label.Center.Y) < 20))
                        {
                            labels.Add(label);
                        }
                    }
                }
            }

            return labels;
        }

        private List<MapLabel> Recognize(Mat image, Rect area)
        {
            byte[] png = image.ImEncode(".png");
            SoftwareBitmap bitmap = Task.Run(async () =>
            {
                using var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(png);
                    await writer.StoreAsync();
                    await writer.FlushAsync();
                    writer.DetachStream();
                }

                stream.Seek(0);
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
                return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            }).GetAwaiter().GetResult();

            using (bitmap)
            {
                OcrResult result = Task.Run(async () => await _engine!.RecognizeAsync(bitmap)).GetAwaiter().GetResult();
                var labels = new List<MapLabel>();
                foreach (OcrLine line in result.Lines)
                {
                    if (line.Words.Count == 0)
                    {
                        continue;
                    }

                    double left = line.Words.Min(word => word.BoundingRect.X);
                    double top = line.Words.Min(word => word.BoundingRect.Y);
                    double right = line.Words.Max(word => word.BoundingRect.X + word.BoundingRect.Width);
                    double bottom = line.Words.Max(word => word.BoundingRect.Y + word.BoundingRect.Height);
                    var bounds = new Rect(
                        area.X + (int)(left / UpScale), area.Y + (int)(top / UpScale),
                        Math.Max(1, (int)((right - left) / UpScale)), Math.Max(1, (int)((bottom - top) / UpScale)));
                    labels.Add(new MapLabel(string.Concat(line.Words.Select(word => word.Text)), bounds));
                }

                return labels;
            }
        }
    }
}
