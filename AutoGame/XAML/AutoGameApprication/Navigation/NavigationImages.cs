using OpenCvSharp;

namespace AutoGameApprication.Navigation
{
    /// <summary>
    /// 移動で使う画像処理。WPF に依存しないので、VisionCheck などの確認ツールからも使える。
    /// 座標はすべて 1280x720 に縮小・拡大した画像上の値。
    /// </summary>
    public static class NavigationImages
    {
        public const int BaseWidth = 1280;
        public const int BaseHeight = 720;

        // ルートのチェックポイントで画面全体を比べるときの大きさ（軽くするため 1/4 にする）。
        public const int CheckpointWidth = 320;
        public const int CheckpointHeight = 180;

        /// <summary>キャプチャ画像を 1280x720 のグレースケールにする。</summary>
        public static Mat ToBaseGray(Mat frame)
        {
            using var resized = new Mat();
            if (frame.Width == BaseWidth && frame.Height == BaseHeight)
            {
                frame.CopyTo(resized);
            }
            else
            {
                InterpolationFlags interpolation = frame.Width > BaseWidth ? InterpolationFlags.Area : InterpolationFlags.Linear;
                Cv2.Resize(frame, resized, new Size(BaseWidth, BaseHeight), 0, 0, interpolation);
            }

            return ToGray(resized);
        }

        private static Mat ToGray(Mat image)
        {
            var gray = new Mat();
            switch (image.Channels())
            {
                case 1:
                    image.CopyTo(gray);
                    break;
                case 4:
                    Cv2.CvtColor(image, gray, ColorConversionCodes.BGRA2GRAY);
                    break;
                default:
                    Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
                    break;
            }

            return gray;
        }

        public static byte[] EncodePng(Mat image) => image.ImEncode(".png");

        public static Mat DecodeGrayPng(byte[] png) => Cv2.ImDecode(png, ImreadModes.Grayscale);

        /// <summary>マップ画面のカーソル（cx, cy）の周りを切り出す。目的地の登録に使う。</summary>
        public static Mat CropAround(Mat baseGray, int cx, int cy, int size)
        {
            Rect rect = new Rect(cx - size / 2, cy - size / 2, size, size)
                .Intersect(new Rect(0, 0, baseGray.Width, baseGray.Height));
            if (rect.Width < size / 2 || rect.Height < size / 2)
            {
                throw new InvalidOperationException("カーソルの位置が画面の端すぎるため、目的地の画像を切り出せません。");
            }

            return new Mat(baseGray, rect).Clone();
        }

        /// <summary>
        /// 目的地の画像を画面から探す。中央（カーソルのアイコンが映っていた所）と、
        /// 上端の labelHeight 行（地名の札が出る所）は照合に使わない。
        /// 戻り値の Center は見つかった場所の中心、Score は一致度（0〜1）。
        /// </summary>
        public static (Point2d Center, double Score) FindTemplate(Mat baseGray, Mat template, int holeSize, int labelHeight = 0, Rect? searchArea = null)
        {
            Rect area = (searchArea ?? new Rect(0, 0, baseGray.Width, baseGray.Height))
                .Intersect(new Rect(0, 0, baseGray.Width, baseGray.Height));
            if (template.Width > area.Width || template.Height > area.Height)
            {
                return (new Point2d(), 0);
            }

            using var region = new Mat(baseGray, area);

            using var mask = new Mat(template.Size(), MatType.CV_8UC1, Scalar.All(255));
            if (holeSize > 0)
            {
                int hole = Math.Min(holeSize, Math.Min(template.Width, template.Height) - 4);
                Cv2.Rectangle(mask,
                    new Rect((template.Width - hole) / 2, (template.Height - hole) / 2, hole, hole),
                    Scalar.All(0), -1);
            }

            if (labelHeight > 0)
            {
                Cv2.Rectangle(mask, new Rect(0, 0, template.Width, Math.Min(labelHeight, template.Height / 3)), Scalar.All(0), -1);
            }

            using var result = new Mat();
            Cv2.MatchTemplate(region, template, result, TemplateMatchModes.CCoeffNormed, mask);
            // マスク付きの照合は平坦な場所で NaN や 1 を超える値になることがあるので整える。
            Cv2.PatchNaNs(result, 0);
            Cv2.Threshold(result, result, 1.0, 1.0, ThresholdTypes.Trunc);
            Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
            var center = new Point2d(area.X + location.X + template.Width / 2.0, area.Y + location.Y + template.Height / 2.0);
            return (center, double.IsFinite(max) ? max : 0);
        }

        /// <summary>チェックポイント用に画面全体を小さくしたもの。</summary>
        public static Mat ToCheckpointImage(Mat frame)
        {
            using Mat gray = ToBaseGray(frame);
            var small = new Mat();
            Cv2.Resize(gray, small, new Size(CheckpointWidth, CheckpointHeight), 0, 0, InterpolationFlags.Area);
            return small;
        }

        /// <summary>チェックポイントの画像どうしの一致度（0〜1）。</summary>
        public static double CompareCheckpoint(Mat checkpoint, Mat current)
        {
            if (checkpoint.Size() != current.Size())
            {
                return 0;
            }

            using var result = new Mat();
            Cv2.MatchTemplate(current, checkpoint, result, TemplateMatchModes.CCoeffNormed);
            double value = result.Get<float>(0, 0);
            return double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
        }
    }
}
