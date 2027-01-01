using AutoGameApprication.Controller;
using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>目的地までの進み方。</summary>
    public enum TravelStyle
    {
        /// <summary>走り、くり返しジャンプして滑空する。</summary>
        Glide,

        /// <summary>滑空中に ZR を押して、飛行モードで進む。</summary>
        FlyWithZR,

        /// <summary>滑空中に左スティックを押し込んで、飛行モードで進む。</summary>
        FlyWithLeftStick
    }

    // 飛行モードで空を進み、目的地の手前で降りる。
    // 実機でまだ確かめていない見込みの値: 始めるボタン、上下の向き、速さ、B で飛行が終わること。
    public sealed partial class FieldTraveler
    {
        /// <summary>離陸の B から、飛行モードのボタンまで。間に滑空の B が入る。</summary>
        private const int FlightButtonDelay = 1000;

        /// <summary>飛び始めてから、上へ向かう時間。</summary>
        private const int ClimbTime = 3500;

        /// <summary>これより遠ければ飛び立つ。</summary>
        private const double TakeOffDistance = 70;

        /// <summary>これより近づいたら飛行をやめて降りる。降りる間にも進む。</summary>
        private const double LandDistance = 32;

        /// <summary>飛んでいれば 1 秒にこれより速い（走る速さは約 10px）。</summary>
        private const double FlyingSpeed = 12;

        /// <summary>この時間ずっと遅ければ、飛べていないとみなす。</summary>
        private const int NotFlyingTime = 5000;

        /// <summary>これより遅ければ、止まっているのか、模様が無くて読めないのか分からない。</summary>
        private const double ReadablePace = 3;

        /// <summary>水の上などで速さを測れない間は、この時間ごとに飛び直す。</summary>
        private const int UnmeasuredFlight = 20000;

        /// <summary>続けてこの回数飛べなければ、滑空で進む。</summary>
        private const int MaxFailedFlights = 3;

        private long? _takeOffAt;
        private long _climbUntil;
        private long _fastAt;
        private long _measuredAt;

        /// <summary>向きによらない速さ。曲がっている間も小さくならない。</summary>
        private double _pace;
        private bool _flew;
        private int _failedFlights;

        public TravelStyle Style { get; init; }

        private void ResetFlight()
        {
            _takeOffAt = null;
            _flew = false;
        }

        /// <summary>近づけない時に、もう一度上へ向かう。</summary>
        private void ClimbAgain(long now) => _climbUntil = now + ClimbTime;

        /// <summary>飛んで進む間は操作を送って true。飛ばずに進む時は false。</summary>
        private bool Fly(long now, double distance, Point2d direction, CancellationToken cancellationToken)
        {
            if (Style == TravelStyle.Glide || _failedFlights >= MaxFailedFlights)
            {
                return false;
            }

            if (_takeOffAt is not { } from)
            {
                if (distance < TakeOffDistance)
                {
                    return false;
                }

                _takeOffAt = from = now;
                _climbUntil = now + FlightButtonDelay + ClimbTime;
                _fastAt = now + FlightButtonDelay + 1500;
                _flew = false;
            }

            long since = now - from;
            if (since < FlightButtonDelay + PressTime)
            {
                ushort buttons = since switch
                {
                    < PressTime => SwitchButton.B.ToMask(),
                    >= GlideDelay and < GlideDelay + PressTime => SwitchButton.B.ToMask(),
                    >= FlightButtonDelay => (Style == TravelStyle.FlyWithZR ? SwitchButton.ZR : SwitchButton.LeftStickClick).ToMask(),
                    _ => 0
                };
                Steer(direction, 1, buttons);
                return true;
            }

            if (distance <= LandDistance)
            {
                _log($"目的地の近くなので、降ります（残り {distance:F0}）。");
                Stop();
                _pad.Send(SwitchButton.B.ToMask(), 0x80, 0x80, 0x80);
                _pad.Wait(PressTime, cancellationToken);
                Stop();
                ResetFlight();
                return false;
            }

            if (now - _measuredAt < 500 && _pace >= ReadablePace)
            {
                if (_pace >= FlyingSpeed)
                {
                    _fastAt = now;
                    if (!_flew)
                    {
                        _flew = true;
                        _failedFlights = 0;
                        _log($"飛んでいます（速さ {_pace:F1}）。");
                    }
                }
                else if (now - _fastAt > NotFlyingTime)
                {
                    FailFlight("速さが出ない");
                    return false;
                }
            }
            else
            {
                _fastAt = Math.Max(_fastAt, now);
                if (since > UnmeasuredFlight)
                {
                    _log("速さを測れないまま時間がたったので、飛び直します。");
                    ResetFlight();
                    return false;
                }
            }

            SteerInFlight(direction, now < _climbUntil ? 0.7 : 0);
            return true;
        }

        private void FailFlight(string reason)
        {
            _failedFlights += _flew ? 0 : 1;
            _log(_failedFlights >= MaxFailedFlights ? "飛べないので、滑空で進みます。" : $"飛び直します（{reason}、{_pace:F1}）。");
            ResetFlight();
        }

        /// <summary>飛行中は勝手に前へ進むとみて、左スティックの左右で向き、上下で高さを変える。climb は上へ向かう強さ。</summary>
        private void SteerInFlight(Point2d direction, double climb)
        {
            _push = direction * (1 / Math.Max(MinimapView.Length(direction), 1e-6));
            Point2d onScreen = MinimapView.Turn(direction, _north);
            double degrees = Math.Atan2(onScreen.X, -onScreen.Y) * 180 / Math.PI;
            double turn = Math.Abs(degrees) < 4 ? 0 : Math.Clamp(degrees / 45, -1, 1);
            _pad.Send(0, (byte)Math.Round(128 + 127 * turn), (byte)Math.Round(128 - 127 * climb), 0x80);
        }
    }
}
