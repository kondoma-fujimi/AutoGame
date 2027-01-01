using AutoGameApprication.Controller;
using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>
    /// コライドンに乗った状態を保つ。乗っていればジャンプで崖や段差を登れるので、フィールドの移動は乗った状態を基本にする。
    /// 乗っているかは、画面の真ん中に赤い体が大きく見えるかで決める。毎回の画面を See に渡しておく。
    /// 崖を登っている間は後ろ姿が小さく、歩きと見分けられない。崖で＋を押すと落ちるので、呼ぶ側で速さも確かめる。
    /// </summary>
    public sealed class RideKeeper
    {
        /// <summary>赤さ（%）の真ん中の値。歩きは 0〜4.4、乗っている時は 5〜20（2027-01-01 の実機の画面）。サバンナの泥の赤茶色は色相 8〜12 なので、数えない。</summary>
        private const double OnFoot = 4.8, Riding = 5.5;

        /// <summary>この時間に見た画面の、真ん中の値で決める。ジャンプなどの一瞬の姿勢では決めない。</summary>
        private const int Window = 1500;

        private const int PressTime = 120;

        private readonly IFieldPad _pad;
        private readonly Queue<(long At, double Red)> _seen = new();

        public RideKeeper(IFieldPad pad)
        {
            _pad = pad;
        }

        /// <summary>主人公の体のあたりの赤さ（%）。画面は 1280x720。</summary>
        public static double Measure(Mat screen)
        {
            using var body = new Mat(screen, new Rect(560, 330, 170, 385));
            using var hsv = new Mat();
            using var low = new Mat();
            using var high = new Mat();
            Cv2.CvtColor(body, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(0, 90, 50), new Scalar(6, 255, 255), low);
            Cv2.InRange(hsv, new Scalar(160, 90, 50), new Scalar(180, 255, 255), high);
            Cv2.BitwiseOr(low, high, low);
            return 100.0 * Cv2.CountNonZero(low) / (body.Rows * body.Cols);
        }

        /// <summary>フィールドの画面を 1 枚見る。</summary>
        public void See(Mat screen)
        {
            long now = _pad.NowMilliseconds;
            _seen.Enqueue((now, Measure(screen)));
            while (_seen.Count > 0 && now - _seen.Peek().At > Window)
            {
                _seen.Dequeue();
            }
        }

        /// <summary>見た画面を忘れる。戦闘の後や、乗り降りをした後に呼ぶ。</summary>
        public void Forget() => _seen.Clear();

        /// <summary>乗っていれば true、歩いていれば（崖を登っている時も）false、まだ決められなければ null。</summary>
        public bool? LooksRiding
        {
            get
            {
                if (_seen.Count < 5 || _pad.NowMilliseconds - _seen.Peek().At < Window * 0.6)
                {
                    return null;
                }

                double red = _seen.Select(item => item.Red).Order().ElementAt(_seen.Count / 2);
                return red >= Riding ? true : red <= OnFoot ? false : null;
            }
        }

        /// <summary>＋を押す（乗る・降りるの切り替え）。赤い体が見えるようになれば true（乗った）、見えなくなれば false（降りた）、決められなければ null。</summary>
        public bool? Toggle(CancellationToken cancellationToken)
        {
            double before = Look(cancellationToken);
            _pad.Send(SwitchButton.Plus.ToMask(), 0x80, 0x80, 0x80);
            _pad.Wait(PressTime, cancellationToken);
            _pad.Release();
            _pad.Wait(2500, cancellationToken);
            double after = Look(cancellationToken);
            Forget();
            return after - before > 3.5 ? true : after - before < -3.5 ? false : null;
        }

        /// <summary>＋を押して乗る。乗っていて降りてしまった時は、もう一度押す。乗れたと分かれば true、決められなければ null。</summary>
        public bool? Mount(Action<string> log, CancellationToken cancellationToken)
        {
            bool? mounted = Toggle(cancellationToken);
            if (mounted == false)
            {
                log("乗っていたのに降りたので、乗り直します。");
                mounted = Toggle(cancellationToken);
            }

            if (mounted == true)
            {
                log("ライドポケモンに乗りました。");
            }

            return mounted;
        }

        private double Look(CancellationToken cancellationToken)
        {
            using Mat screen = _pad.Capture(cancellationToken);
            return Measure(screen);
        }
    }
}
