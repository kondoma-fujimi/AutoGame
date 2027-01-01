using AutoGameApprication.Controller;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>フィールドでの入力と画面取得。実機では NavigationRunner が、確認ツールでは作り物のフィールドが実装する。</summary>
    public interface IFieldPad
    {
        long NowMilliseconds { get; }

        void Send(ushort buttons, byte leftX, byte leftY, byte rightX);

        void Release();

        void Wait(int milliseconds, CancellationToken cancellationToken);

        /// <summary>新しい画面を 1280x720 で 1 枚取る（呼び出し側で Dispose する）。</summary>
        Mat Capture(CancellationToken cancellationToken);
    }

    /// <summary>
    /// 旗を立てた目的地まで、ライドポケモンで向かう。
    /// 向きは、マップで測った目的地までの長さから動いた量（ミニマップの絵のずれ）を引いて求め、ミニマップに旗が見えればその位置で直す。
    /// くり返しジャンプして滑空し、地面にいるポケモンにぶつかりにくくする。近づかなくなったら、ジャンプ、回り道の順に試す。
    /// </summary>
    public sealed class FieldTraveler
    {
        /// <summary>右スティックをいっぱいに倒した時に、1 秒で回る角度。</summary>
        private const double TurnSpeed = 95;

        /// <summary>この近さ（ミニマップの px。走って 1 秒が約 5）で着いたとみなす。</summary>
        private const double ArriveDistance = 4;

        /// <summary>これより近ければ、行きすぎないようにジャンプせず、ゆっくり進む。</summary>
        private const double SlowDistance = 14;

        /// <summary>旗が消えた時に、これより近ければ着いたとみなす（着くと旗は消える）。</summary>
        private const double FlagGoneDistance = 12;

        /// <summary>ジャンプから次のジャンプまで。滑空中に B を押すと落ちるので、短くしすぎない。</summary>
        private const int JumpInterval = 6000;

        /// <summary>ジャンプの B から、滑空の B まで。</summary>
        private const int GlideDelay = 450;

        private const int PressTime = 120;

        /// <summary>歩く速さは 1 秒に約 5px。進めているのにこれより遅ければ、ライドポケモンに乗っていない。</summary>
        private const double WalkingSpeed = 6.5;

        /// <summary>この時間ずっと歩く速さなら、乗り直す。</summary>
        private const int WalkingTime = 5000;

        /// <summary>この時間、近づけなければ、進み方を変える。</summary>
        private const int StuckTime = 4000;

        /// <summary>近づいたとみなす量。</summary>
        private const double ProgressStep = 2;

        /// <summary>回り道の向き（目的地の向きから何度か）と時間。うまくいかないたびに次を試す。</summary>
        private static readonly (double Angle, int Milliseconds)[] Detours =
        {
            (0, 1500), (55, 3000), (-55, 3000), (95, 5000), (-95, 5000), (140, 6000), (-140, 6000), (90, 9000), (-90, 9000)
        };

        private readonly IFieldPad _pad;
        private readonly Action<string> _log;
        private readonly MinimapOdometer _odometer = new();

        private Point2d _remaining;
        private Point2d _speed;
        private double _north;
        private long _lastRead;
        private int _flagSeen;
        private int _flagMissing;

        public FieldTraveler(IFieldPad pad, Action<string> log)
        {
            _pad = pad;
            _log = log;
        }

        /// <summary>フィールドでない画面（戦闘など）が続いた時に呼ぶ。続けられなければ例外を投げる。</summary>
        public Action<CancellationToken>? Interrupted { get; init; }

        /// <summary>進み方を全部試しても近づけない時に、マップを開いて目的地までの長さを測り直す。分からなければ null。</summary>
        public Func<CancellationToken, Point2d?>? Remeasure { get; init; }

        public TimeSpan TimeLimit { get; init; } = TimeSpan.FromMinutes(8);

        /// <summary>目的地までの残り（ミニマップの px、北が上）。</summary>
        public Point2d Remaining => _remaining;

        /// <summary>toTarget（北が上。X は東、Y は南が +。ミニマップの px）の所まで向かう。着いたら戻る。</summary>
        public void Travel(Point2d toTarget, CancellationToken cancellationToken)
        {
            _remaining = toTarget;
            _flagSeen = _flagMissing = 0;
            _odometer.Reset();
            try
            {
                EnsureRiding(cancellationToken);
                long start = _pad.NowMilliseconds;
                for (int round = 0; ; round++)
                {
                    long left = (long)TimeLimit.TotalMilliseconds - (_pad.NowMilliseconds - start);
                    if (left <= 0)
                    {
                        throw new NavigationException($"時間内に着けませんでした（残り {MinimapView.Length(_remaining):F0}）。");
                    }

                    if (Approach(left, cancellationToken))
                    {
                        return;
                    }

                    _pad.Release();
                    if (round >= 2 || Remeasure?.Invoke(cancellationToken) is not { } measured)
                    {
                        throw new NavigationException($"回り道をしても目的地に近づけませんでした（残り {MinimapView.Length(_remaining):F0}）。");
                    }

                    _log($"マップで測り直しました（残り {MinimapView.Length(measured):F0}）。もう一度向かいます。");
                    _remaining = measured;
                    _odometer.Reset();
                }
            }
            finally
            {
                _pad.Release();
                _odometer.Dispose();
            }
        }

        /// <summary>近づき続ける。着いたら true、進み方を全部試しても近づけないか時間切れなら false。</summary>
        private bool Approach(long timeLimit, CancellationToken cancellationToken)
        {
            long start = _pad.NowMilliseconds, progressAt = start, jumpAt = start + 1500, detourUntil = 0, dashAt = start + 500, logAt = start, walkingFrom = start;
            double nearest = double.MaxValue, best = double.MaxValue;
            Point2d detour = default;
            int attempt = 0, remounts = 0;
            while (_pad.NowMilliseconds - start < timeLimit)
            {
                if (!Read(cancellationToken))
                {
                    _pad.Release();
                    WaitForField(cancellationToken);
                    progressAt = _pad.NowMilliseconds;
                    dashAt = progressAt + 500;
                    jumpAt = progressAt + 1500;
                    continue;
                }

                long now = _pad.NowMilliseconds;
                double distance = MinimapView.Length(_remaining);
                if (distance <= ArriveDistance || (_flagSeen >= 5 && _flagMissing >= 8 && distance <= FlagGoneDistance))
                {
                    _pad.Release();
                    if (_flagMissing > 8 && distance <= ArriveDistance && Remeasure?.Invoke(cancellationToken) is { } measured && MinimapView.Length(measured) > ArriveDistance * 1.5)
                    {
                        // 旗を見ずに着いた時は、数えた長さのずれをマップで確かめる。
                        _log($"マップで確かめると、あと {MinimapView.Length(measured):F0} ありました。続けて向かいます。");
                        _remaining = measured;
                        _odometer.Reset();
                        nearest = double.MaxValue;
                        progressAt = _pad.NowMilliseconds;
                        dashAt = progressAt + 500;
                        continue;
                    }

                    return true;
                }

                if (now >= logAt)
                {
                    logAt = now + 10000;
                    _log($"テラスタルまで残り {distance:F0}（ミニマップの旗: {(_flagMissing == 0 && _flagSeen > 0 ? "見えている" : "見えない")}）。");
                }

                if (distance < nearest - ProgressStep)
                {
                    nearest = distance;
                    progressAt = Math.Max(progressAt, now);
                }
                else if (now > detourUntil && now - progressAt > StuckTime)
                {
                    if (distance < best - 10)
                    {
                        // 前に止まった所より先へ進めたので、進み方を最初から試す。
                        best = distance;
                        attempt = 0;
                    }

                    if (attempt >= Detours.Length)
                    {
                        return false;
                    }

                    (double angle, int length) = Detours[attempt++];
                    // 進むうちに目的地の向きが変わっても、崖に沿ってまっすぐ進めるように、始めた時の向きに決めておく。
                    detour = MinimapView.Turn(_remaining, angle);
                    _log(angle == 0 ? "近づけないので、ジャンプします。" : $"近づけないので、{(angle > 0 ? "右" : "左")}へ {Math.Abs(angle):F0} 度の向きに回り道します。");
                    detourUntil = now + length;
                    progressAt = detourUntil;
                    jumpAt = now;
                    // 離れてから戻る分を、近づいたと数えられるようにする。
                    nearest = double.MaxValue;
                }

                bool near = distance < SlowDistance && now > detourUntil;
                if (near || MinimapView.Length(_speed) is < 3 or > WalkingSpeed)
                {
                    walkingFrom = now;
                }
                else if (now - walkingFrom > WalkingTime && remounts < 3)
                {
                    remounts++;
                    _log("歩く速さのままなので、ライドポケモンに乗り直します。");
                    PressPlus(cancellationToken);
                    _odometer.Reset();
                    _speed = default;
                    progressAt = walkingFrom = _pad.NowMilliseconds;
                    dashAt = progressAt + 500;
                    jumpAt = progressAt + 1500;
                    continue;
                }

                ushort buttons = 0;
                if (!near)
                {
                    long sinceJump = now - jumpAt;
                    if (sinceJump >= JumpInterval)
                    {
                        jumpAt = now;
                        sinceJump = 0;
                    }

                    if (sinceJump is >= 0 and < PressTime || sinceJump is >= GlideDelay and < GlideDelay + PressTime)
                    {
                        buttons |= SwitchButton.B.ToMask();
                    }
                    else if (now >= dashAt && now < dashAt + PressTime)
                    {
                        // 空中で押すと「ひこう」になるので、走り始めにだけ押す。
                        buttons |= SwitchButton.LeftStickClick.ToMask();
                    }
                }

                Steer(now <= detourUntil ? detour : _remaining, near ? 0.6 : 1, buttons);
                _pad.Wait(40, cancellationToken);
            }

            return false;
        }

        /// <summary>direction（北が上）の向きへ進む。画面も同じ向きへ回す。</summary>
        private void Steer(Point2d direction, double strength, ushort buttons)
        {
            Point2d onScreen = MinimapView.Turn(direction, _north);
            double angle = Math.Atan2(onScreen.X, -onScreen.Y);
            double degrees = angle * 180 / Math.PI;
            double turn = Math.Abs(degrees) < 4 ? 0 : Math.Clamp(degrees / 0.5 / TurnSpeed, -1, 1);
            _pad.Send(buttons,
                (byte)Math.Round(128 + 127 * strength * Math.Sin(angle)),
                (byte)Math.Round(128 - 127 * strength * Math.Cos(angle)),
                (byte)Math.Round(128 + 127 * turn));
        }

        /// <summary>画面を 1 枚読み、残りを更新する。フィールドの画面でなければ false。</summary>
        private bool Read(CancellationToken cancellationToken)
        {
            using Mat screen = _pad.Capture(cancellationToken);
            // 「N」が旗などに隠れている間は、前に読んだ向きを使う。旗も同じ向きで読むので、画面の上での進む向きは変わらない。
            double? read = MinimapView.ReadNorth(screen);
            bool bright = read is null ? FieldScreen.IsBrightField(screen) : FieldScreen.HasBrightMarker(screen);
            if ((read ?? (bright ? _north : null)) is not { } north)
            {
                return false;
            }

            Point2d? found = MinimapView.FindFlag(screen, north, _remaining);
            // すぐ近くの旗は、主人公の黄色い丸を隠す。
            if (!bright && !(found is { } covering && MinimapView.Length(covering) < 24))
            {
                return false;
            }

            _north = north;
            long now = _pad.NowMilliseconds;
            double seconds = Math.Clamp((now - _lastRead) / 1000.0, 0, 0.5);
            _lastRead = now;
            if (read is null)
            {
                _odometer.Reset();
            }

            if (read is not null && _odometer.Update(screen, north) is { } moved)
            {
                _remaining -= moved;
                if (seconds > 0)
                {
                    _speed = _speed * 0.8 + moved * (0.2 / seconds);
                }
            }
            else
            {
                // 水の上など、模様が無くて測れない所。直前の速さで進んでいるとみなす。
                _remaining -= _speed * seconds;
            }

            if (found is not { } flag)
            {
                _flagMissing++;
                return true;
            }

            _flagSeen++;
            _flagMissing = 0;
            double length = MinimapView.Length(flag);
            if (length < MinimapView.EdgeRadius)
            {
                _remaining = flag;
            }
            else
            {
                // ふちの旗は向きだけを使う。長さは、少なくともふちまではある。
                _remaining = flag * (Math.Max(MinimapView.Length(_remaining), length) / length);
            }

            return true;
        }

        /// <summary>フィールドの画面に戻るまで待つ。戻らなければ、戦闘かどうかを Interrupted に確かめてもらう。</summary>
        private void WaitForField(CancellationToken cancellationToken)
        {
            long start = _pad.NowMilliseconds;
            bool asked = false;
            while (true)
            {
                if (Read(cancellationToken))
                {
                    return;
                }

                long waited = _pad.NowMilliseconds - start;
                if (waited > 2500 && !asked)
                {
                    asked = true;
                    Interrupted?.Invoke(cancellationToken);
                }
                else if (waited > 30000)
                {
                    throw new NavigationException("フィールドの画面に戻らないので止めました。画面を確かめてください。");
                }

                _pad.Wait(150, cancellationToken);
            }
        }

        /// <summary>
        /// ライドポケモンに乗る。＋は乗る・降りるの切り替えなので、押す前と後の速さを比べて、速い方にする。
        /// </summary>
        private void EnsureRiding(CancellationToken cancellationToken)
        {
            double before = MeasureSpeed(cancellationToken);
            PressPlus(cancellationToken);
            double after = MeasureSpeed(cancellationToken);
            _log($"ライドポケモンに乗りました（速さ {before:F1} → {after:F1}）。");
            if (after < before * 0.8)
            {
                _log("乗っていたのに降りたようなので、乗り直します。");
                PressPlus(cancellationToken);
            }
        }

        private void PressPlus(CancellationToken cancellationToken)
        {
            _pad.Send(SwitchButton.Plus.ToMask(), 0x80, 0x80, 0x80);
            _pad.Wait(PressTime, cancellationToken);
            _pad.Release();
            _pad.Wait(2500, cancellationToken);
        }

        /// <summary>目的地へ少し進み、1 秒に動いた量（ミニマップの px）を返す。</summary>
        private double MeasureSpeed(CancellationToken cancellationToken)
        {
            if (!Read(cancellationToken))
            {
                WaitForField(cancellationToken);
            }

            long start = _pad.NowMilliseconds;
            long measureFrom = 0;
            Point2d from = default;
            double best = 0;
            while (_pad.NowMilliseconds - start < 1800)
            {
                Steer(_remaining, 1, 0);
                _pad.Wait(40, cancellationToken);
                if (!Read(cancellationToken))
                {
                    _pad.Release();
                    WaitForField(cancellationToken);
                    break;
                }

                long now = _pad.NowMilliseconds;
                if (measureFrom == 0 && now - start >= 800)
                {
                    measureFrom = now;
                    from = _remaining;
                }
                else if (measureFrom > 0 && now - measureFrom >= 500)
                {
                    best = MinimapView.Length(from - _remaining) * 1000 / (now - measureFrom);
                }
            }

            _pad.Release();
            return best;
        }
    }
}
