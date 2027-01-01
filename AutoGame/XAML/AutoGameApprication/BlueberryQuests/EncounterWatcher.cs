using AutoGameApprication.FieldSearch;
using OpenCvSharp;

namespace AutoGameApprication.BlueberryQuests
{
    /// <summary>
    /// 戦闘の始まりに、色違いの時だけ出る黄色い星の演出を見張る。体の色を覚えていない種類でも使える。
    /// 演出は 1 秒足らずで、コマンドが出る前に終わるので、フィールドにいる時から続けて画面を渡す（1 秒に 5 枚以上）。
    /// メニューや地図の黄色にも反応するので、戦闘のコマンドが出てから LooksShiny を見る。
    /// </summary>
    public sealed class EncounterWatcher
    {
        /// <summary>明るい黄色の割合。色違いのギャラドス（2 回）で 0.95% と 1.32%、普通の色の 64 回では最大 0.08%。</summary>
        private const double StarRatio = 0.003;
        private const double LemonRatio = 0.0016;

        /// <summary>フィールドの画面が消えてから、相手の大写しが終わるまで。</summary>
        private const long IntroMilliseconds = 3600;

        /// <summary>星が出るのは、フィールドの画面が消えてから 2.2〜2.6 秒。ここまで見ていなければ、色違いではないと言い切れない。</summary>
        private const long StarMilliseconds = 2200;

        private long? _lastField;
        private bool _ended;

        /// <summary>この戦闘の始まりを、最初から見ていたか。false なら、色違いではないと言い切れない。</summary>
        public bool SawIntro { get; private set; }

        /// <summary>この戦闘で見た、明るい黄色の割合の最大。</summary>
        public double Brightest { get; private set; }

        public bool LooksShiny => Brightest >= StarRatio;

        /// <param name="frame">1280x720 の画面。</param>
        public void Add(Mat frame, long milliseconds)
        {
            if (FieldScreen.IsBrightField(frame))
            {
                _lastField = milliseconds;
                _ended = false;
                SawIntro = false;
                Brightest = 0;
                return;
            }

            if (_ended || _lastField is not { } field)
            {
                return;
            }

            long passed = milliseconds - field;
            if (passed > IntroMilliseconds || passed > 1000 && HasBattleFrame(frame))
            {
                _ended = true;
                return;
            }

            SawIntro |= passed > StarMilliseconds;
            Brightest = Math.Max(Brightest, StarYellow(frame));
        }

        /// <summary>
        /// 明るい黄色の割合。昼のサバンナの枯れ草も明るい黄色（色相 20〜30）で画面いっぱいに出るので、
        /// 星にだけある緑がかった黄色（色相 33〜40）が無い画面は 0 にする（星 0.003、枯れ草 0.0012 まで）。
        /// </summary>
        private static double StarYellow(Mat frame)
        {
            using var hsv = new Mat();
            using var yellow = new Mat();
            using var lemon = new Mat();
            Cv2.CvtColor(frame, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(33, 61, 235), new Scalar(40, 255, 255), lemon);
            double pixels = frame.Width * frame.Height;
            if (Cv2.CountNonZero(lemon) / pixels < LemonRatio)
            {
                return 0;
            }

            Cv2.InRange(hsv, new Scalar(12, 61, 235), new Scalar(32, 255, 255), yellow);
            return Cv2.CountNonZero(yellow) / pixels;
        }

        /// <summary>こちらのポケモンが出る時に、画面の上下の端に引かれる黄色い線。昼の枯れ草（彩度 190 まで）は、線より色が薄い。</summary>
        private static bool HasBattleFrame(Mat frame)
        {
            int count = 0;
            foreach (int y in new[] { 0, frame.Height - 2 })
            {
                using var edge = new Mat(frame, new Rect(0, y, frame.Width, 2));
                using var hsv = new Mat();
                using var yellow = new Mat();
                Cv2.CvtColor(edge, hsv, ColorConversionCodes.BGR2HSV);
                Cv2.InRange(hsv, new Scalar(16, 191, 141), new Scalar(34, 255, 255), yellow);
                count += Cv2.CountNonZero(yellow);
            }

            return count > frame.Width * 4 * 0.15;
        }
    }
}
