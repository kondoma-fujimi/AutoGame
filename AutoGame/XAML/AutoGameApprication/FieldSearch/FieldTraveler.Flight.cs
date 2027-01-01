using AutoGameApprication.Controller;
using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>目的地までの進み方。</summary>
    public enum TravelStyle
    {
        /// <summary>走り、くり返しジャンプして滑空する。</summary>
        Glide,

        /// <summary>ライド技の「ひこう」で飛ぶ。飛べない所は滑空で進む。</summary>
        Fly
    }

    // ライド技の「ひこう」で空を進み、目的地の手前で降りる。
    // 実機で確かめた操作（設定の「ライド技：ひこう 上／下」はノーマル）:
    // 滑空中に左スティックを前に倒したまま押し込むと飛行になる（離していると、ならない）。前に倒すと上がり、離すと水平に進み続ける。
    // 左右で体を傾けて 1 秒に約 25 度曲がる。B で落ちて、そのまま着地する。崖に当たると、はりついて止まる。
    public sealed partial class FieldTraveler
    {
        /// <summary>飛び始めてから、上へ向かう時間。</summary>
        private const int ClimbTime = 5000;

        /// <summary>これより遠ければ飛び立つ。</summary>
        private const double TakeOffDistance = 60;

        /// <summary>これより近づいたら飛行をやめて降りる。</summary>
        private const double LandDistance = 20;

        /// <summary>飛行中は曲がるのが遅いので、目的地がこの角度（度）の中に見えてから飛び立つ。</summary>
        private const double TakeOffAngle = 15;

        /// <summary>飛行は、上がる間が 1 秒に約 6.5px（パルデア）から 8.5px（テラリウムドーム）で、水平だともっと速い。これより遅ければ、崖に当たったか降りている。</summary>
        private const double FlyingSpeed = 3;

        /// <summary>この時間ずっと遅ければ、飛行は終わったとみなす。</summary>
        private const int FlightOverTime = 2000;

        /// <summary>水の上などで速さを読めない間は、この時間ごとに飛び直す。飛んでいる間の B は落ちるが、すぐ次の B で滑空に戻る。</summary>
        private const int UnmeasuredFlight = 30000;

        /// <summary>飛行が終わった所では、しばらく今までの進み方で進む（崖なら登る）。</summary>
        private const int GroundTime = 4000;

        /// <summary>滑空の B から、左スティックを押し込むまでの時間と、くり返す間。</summary>
        private const int FirstClick = 200, ClickInterval = 800;

        /// <summary>飛べなかった時に、滑空が終わるのを待つ時間。</summary>
        private const int GlideTime = 2500;

        /// <summary>続けてこの回数飛べなければ、しばらく滑空で進む。</summary>
        private const int MaxFailedFlights = 3;

        private long? _flyingFrom;
        private long _nextTakeOff;
        private long _climbUntil;
        private long _fastAt;
        private long _measuredAt;

        /// <summary>向きによらない速さ。曲がっている間も小さくならない。</summary>
        private double _pace;
        private int _failedFlights;

        /// <summary>飛行の始まりの光の輪を見張る間、見えた中で一番大きい値。</summary>
        private double? _ring;

        /// <summary>この時刻までは、滑空しているかもしれない。</summary>
        private long _airborneUntil;

        /// <summary>次は、空中から飛び直す時の間合いで押す。</summary>
        private bool _fromAir;

        public TravelStyle Style { get; init; }

        private void ResetFlight() => _flyingFrom = null;

        /// <summary>近づけない時に、もう一度上へ向かう。</summary>
        private void ClimbAgain(long now) => _climbUntil = now + ClimbTime;

        /// <summary>飛んで進む間は操作を送って true。飛ばずに進む時は false。</summary>
        private bool Fly(long now, double distance, Point2d direction, CancellationToken cancellationToken)
        {
            if (Style != TravelStyle.Fly)
            {
                return false;
            }

            if (_flyingFrom is not { } from)
            {
                if (distance < TakeOffDistance || now < _nextTakeOff || Math.Abs(AngleTo(direction)) > TakeOffAngle)
                {
                    return false;
                }

                return TakeOff(direction, cancellationToken);
            }

            if (distance <= LandDistance)
            {
                _log($"目的地の近くなので、降ります（残り {distance:F0}）。");
                Press(default, SwitchButton.B, PressTime, cancellationToken);
                Stop();
                EndFlight(GroundTime);
                return false;
            }

            if (now - _measuredAt >= 500)
            {
                _fastAt = Math.Max(_fastAt, now);
                if (now - from > UnmeasuredFlight)
                {
                    _log("速さを読めないまま時間がたったので、飛び直します。");
                    _fromAir = true;
                    EndFlight(0);
                    return false;
                }
            }
            else if (_pace >= FlyingSpeed)
            {
                _fastAt = now;
            }
            else if (now - _fastAt > FlightOverTime)
            {
                _log($"飛行が止まりました（速さ {_pace:F1}）。しばらく地上を進みます。");
                EndFlight(GroundTime);
                return false;
            }

            SteerInFlight(direction, now < _climbUntil ? 1 : 0);
            return true;
        }

        private void EndFlight(int wait)
        {
            ResetFlight();
            _nextTakeOff = _pad.NowMilliseconds + wait;
        }

        /// <summary>
        /// ジャンプ、滑空、左スティックの押し込みの順に押して、飛行の始まりの光の輪が見えるかを確かめる。
        /// 平らな地面からは、滑空の B のすぐ後に押し込まないと、飛行になる前に着地する。
        /// 飛んでいる所からは、B の後に宙返りするので、次の B まで間を空ける。
        /// </summary>
        private bool TakeOff(Point2d direction, CancellationToken cancellationToken)
        {
            Press(direction, SwitchButton.B, PressTime, cancellationToken);
            Steer(direction, 1, 0);
            _pad.Wait(_fromAir ? 800 : GlideDelay - PressTime, cancellationToken);
            _fromAir = false;
            Press(direction, SwitchButton.B, 100, cancellationToken);

            // 翼が開ききる前の押し込みは効かない。飛んでいる時に押すと滑空に戻るので、輪が見えたらすぐにやめる。
            long gliding = _pad.NowMilliseconds, clickAt = gliding + FirstClick;
            _ring = 0;
            while (_pad.NowMilliseconds - gliding < 1900 && _ring < FlightRing.Threshold)
            {
                long now = _pad.NowMilliseconds;
                if (now > clickAt + PressTime)
                {
                    clickAt += ClickInterval;
                }

                Steer(direction, 1, now >= clickAt ? SwitchButton.LeftStickClick.ToMask() : (ushort)0);
                _pad.Wait(20, cancellationToken);
                if (!Read(cancellationToken))
                {
                    break;
                }
            }

            double ring = _ring ?? 0;
            _ring = null;
            long end = _pad.NowMilliseconds;
            if (ring < FlightRing.Threshold)
            {
                _failedFlights++;
                bool rest = _failedFlights >= MaxFailedFlights;
                _log($"飛行になりませんでした（光の輪 {ring:F1}%）。{(rest ? "しばらく滑空で進みます。" : "")}");
                _failedFlights = rest ? 0 : _failedFlights;
                // 滑空になっているかもしれないので、降りるまで B を押さない（押すと落ちる）。
                _airborneUntil = end + GlideTime;
                EndFlight(rest ? 15000 : GlideTime);
                return false;
            }

            _log($"飛びました（光の輪 {ring:F1}%）。");
            _failedFlights = 0;
            _flyingFrom = end;
            _climbUntil = end + ClimbTime;
            _fastAt = end + 1000;
            return true;
        }

        private void Press(Point2d direction, SwitchButton button, int milliseconds, CancellationToken cancellationToken)
        {
            if (direction == default)
            {
                _pad.Send(button.ToMask(), 0x80, 0x80, 0x80);
            }
            else
            {
                Steer(direction, 1, button.ToMask());
            }

            _pad.Wait(milliseconds, cancellationToken);
        }

        /// <summary>direction（北が上）が、画面の正面から右へ何度か。</summary>
        private double AngleTo(Point2d direction)
        {
            Point2d onScreen = MinimapView.Turn(direction, _north);
            return Math.Atan2(onScreen.X, -onScreen.Y) * 180 / Math.PI;
        }

        /// <summary>飛行中は勝手に前へ進む。左スティックの左右で曲がり、前に倒すと上がる。climb は上へ向かう強さ。</summary>
        private void SteerInFlight(Point2d direction, double climb)
        {
            _push = direction * (1 / Math.Max(MinimapView.Length(direction), 1e-6));
            double degrees = AngleTo(direction);
            double turn = Math.Abs(degrees) < 3 ? 0 : Math.Clamp(degrees / 20, -1, 1);
            _pad.Send(0, (byte)Math.Round(128 + 127 * turn), (byte)Math.Round(128 - 127 * climb), 0x80);
        }
    }

    /// <summary>飛行が始まる時に、ライドポケモンのまわりに広がる光の輪。</summary>
    public static class FlightRing
    {
        /// <summary>輪が出ると 3.0〜5.0。</summary>
        public const double Threshold = 2.7;

        /// <summary>輪の線はこれより長くつながる（111〜181px）。水しぶきの粒は 42px まで（2027-01-01 の実機の画面）。</summary>
        private const int MinExtent = 85;

        private static readonly Mat Band = MakeBand();

        private static Mat MakeBand()
        {
            var band = new Mat(360, 640, MatType.CV_8UC1, Scalar.All(0));
            Cv2.Circle(band, new Point(320, 170), 180, Scalar.All(255), -1);
            Cv2.Circle(band, new Point(320, 170), 100, Scalar.All(0), -1);
            return band;
        }

        /// <summary>輪が通る範囲のうち、細くて白い線の割合（%）。長くつながった線が無ければ 0。画面は 1280x720。</summary>
        public static double Measure(Mat screen)
        {
            using var small = new Mat();
            using var gray = new Mat();
            using var blurred = new Mat();
            using var lines = new Mat();
            using var bright = new Mat();
            Cv2.Resize(screen, small, new Size(640, 360), 0, 0, InterpolationFlags.Area);
            Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
            Cv2.GaussianBlur(gray, blurred, new Size(0, 0), 4.5);
            Cv2.Subtract(gray, blurred, lines);
            Cv2.Threshold(lines, lines, 35, 255, ThresholdTypes.Binary);
            Cv2.InRange(small, new Scalar(141, 141, 141), new Scalar(255, 255, 255), bright);
            Cv2.BitwiseAnd(lines, bright, lines);
            using var around = new Mat(lines, new Rect(130, 0, 380, 360));
            using var labels = new Mat();
            using var stats = new Mat();
            using var centers = new Mat();
            int count = Cv2.ConnectedComponentsWithStats(around, labels, stats, centers);
            bool isLong = Enumerable.Range(1, Math.Max(count - 1, 0)).Any(label =>
                Math.Max(stats.At<int>(label, (int)ConnectedComponentsTypes.Width), stats.At<int>(label, (int)ConnectedComponentsTypes.Height)) >= MinExtent);
            if (!isLong)
            {
                return 0;
            }

            Cv2.BitwiseAnd(lines, Band, lines);
            return 100.0 * Cv2.CountNonZero(lines) / Cv2.CountNonZero(Band);
        }
    }
}
