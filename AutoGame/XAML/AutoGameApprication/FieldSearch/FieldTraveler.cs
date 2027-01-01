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
    public sealed partial class FieldTraveler
    {
        /// <summary>右スティックをいっぱいに倒した時に、1 秒で回る角度。</summary>
        private const double TurnSpeed = 95;

        /// <summary>この近さ（ミニマップの px。走って 1 秒が約 5）で着いたとみなす。</summary>
        private const double ArriveDistance = 4;

        /// <summary>これより近ければ、行きすぎないようにジャンプせず、ゆっくり進む。</summary>
        private const double SlowDistance = 14;

        /// <summary>旗が消えた時に、これより近ければ着いたとみなす（着くと旗は消える）。</summary>
        private const double FlagGoneDistance = 12;

        /// <summary>結晶はすり抜けられない。これより近くで進めなくなったら、前に着いたとみなす。</summary>
        private const double TouchDistance = 12;

        /// <summary>ジャンプから次のジャンプまで。滑空中なら一度落ちるが、次の B でまた滑空する。</summary>
        private const int JumpInterval = 3500;

        /// <summary>ジャンプの B から、滑空の B まで。</summary>
        private const int GlideDelay = 450;

        private const int PressTime = 120;

        /// <summary>歩く速さは 1 秒に約 5px。進めているのにこれより遅ければ、ライドポケモンに乗っていない。</summary>
        private const double WalkingSpeed = 6.5;

        /// <summary>動いた量を測れない所での、ライド中の速さの見込み（実機の湖で 1 秒に約 8px）。</summary>
        private const double UnmeasuredSpeed = 8;

        /// <summary>この時間ずっと歩く速さなら、乗り直す。</summary>
        private const int WalkingTime = 5000;

        /// <summary>続けてこの回数乗れなければ、歩いて進む。</summary>
        private const int MaxRemounts = 3;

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
        private readonly RideKeeper _ride;

        private Point2d _remaining;
        private Point2d _speed;

        /// <summary>スティックを倒している向き（北が上）と強さ。離していれば 0。</summary>
        private Point2d _push;

        /// <summary>ミニマップの絵のずれだけで測った、動いた量の合計。旗や結晶での直しは入れない。</summary>
        private Point2d _moved;

        /// <summary>旗や結晶の位置で最後に直してから、測れずに見込みで数えた長さ。</summary>
        private double _guessed;

        /// <summary>戦闘などで、フィールドの画面でなかった時間の合計。制限時間に入れない。</summary>
        private long _waited;
        private double _north;
        private long _lastRead;
        private int _flagSeen;
        private int _flagMissing;
        private int _crystalSeen;
        private int _crystalMissing;

        public FieldTraveler(IFieldPad pad, Action<string> log)
        {
            _pad = pad;
            _log = log;
            _ride = new RideKeeper(pad);
        }

        /// <summary>
        /// フィールドでない画面（戦闘など）が続く間、くり返し呼ぶ。渡すのは、フィールドでなくなった時刻。
        /// 片付けて続けられる時は true、まだ分からない時は false。続けられなければ例外を投げる。
        /// </summary>
        public Func<long, CancellationToken, bool>? Interrupted { get; init; }

        /// <summary>進み方を全部試しても近づけない時に、マップを開いて目的地までの長さを測り直す。分からなければ null。</summary>
        public Func<CancellationToken, Point2d?>? Remeasure { get; init; }

        /// <summary>画面と北の向きを渡すと、ミニマップに見える目的地の印（結晶）の候補を、主人公からの位置（北が上）で返す。</summary>
        public Func<Mat, double, IReadOnlyList<Point2d>>? Crystals { get; init; }

        public TimeSpan TimeLimit { get; init; } = TimeSpan.FromMinutes(8);

        /// <summary>目的地までの残り（ミニマップの px、北が上）。</summary>
        public Point2d Remaining => _remaining;

        /// <summary>toTarget（北が上。X は東、Y は南が +。ミニマップの px）の所まで向かう。着いたら戻る。</summary>
        public void Travel(Point2d toTarget, CancellationToken cancellationToken)
        {
            _remaining = toTarget;
            _flagSeen = _flagMissing = _crystalSeen = _crystalMissing = 0;
            _odometer.Reset();
            try
            {
                EnsureRiding(cancellationToken);
                _waited = 0;
                long start = _pad.NowMilliseconds;
                for (int round = 0; ; round++)
                {
                    long left = (long)TimeLimit.TotalMilliseconds - (_pad.NowMilliseconds - start - _waited);
                    if (left <= 0)
                    {
                        throw new NavigationException($"時間内に着けませんでした（残り {MinimapView.Length(_remaining):F0}）。");
                    }

                    if (Approach(left, cancellationToken))
                    {
                        return;
                    }

                    Stop();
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
                Stop();
                _odometer.Dispose();
            }
        }

        /// <summary>近づき続ける。着いたら true、進み方を全部試しても近づけないか時間切れなら false。</summary>
        private bool Approach(long timeLimit, CancellationToken cancellationToken)
        {
            long start = _pad.NowMilliseconds, progressAt = start, jumpAt = start + 1500, detourUntil = 0, dashAt = start + 500, logAt = start, walkingFrom = start;
            double nearest = double.MaxValue, best = double.MaxValue;
            Point2d detour = default;
            long remountAt = start, bumpedFrom = start;
            bool climbing = false;
            int attempt = 0, remounts = 0;
            ResetFlight();
            long waitedBefore = _waited;
            while (_pad.NowMilliseconds - start - (_waited - waitedBefore) < timeLimit)
            {
                if (!Read(cancellationToken))
                {
                    Stop();
                    WaitForField(cancellationToken);
                    progressAt = walkingFrom = _pad.NowMilliseconds;
                    _speed = default;
                    bumpedFrom = remountAt = progressAt;
                    climbing = false;
                    _ride.Forget();
                    dashAt = progressAt;
                    // 逃げたばかりの相手が近くにいるので、すぐに飛んで離れる。
                    jumpAt = progressAt + 250;
                    ResetFlight();
                    continue;
                }

                long now = _pad.NowMilliseconds;
                double distance = MinimapView.Length(_remaining);
                bool crystal = _crystalSeen >= 5;
                if (distance <= ArriveDistance
                    || (_flagSeen >= 5 && _flagMissing >= 8 && !crystal && distance <= FlagGoneDistance)
                    || (crystal && distance <= TouchDistance && now > detourUntil && now - progressAt > 3000))
                {
                    Stop();
                    ResetFlight();
                    if (_flagMissing > 8 && (!crystal || _guessed > 8) && distance <= ArriveDistance && Remeasure?.Invoke(cancellationToken) is { } measured && MinimapView.Length(measured) > ArriveDistance * 1.5)
                    {
                        // 旗を見ずに着いた時は、数えた長さのずれをマップで確かめる。
                        _log($"マップで確かめると、あと {MinimapView.Length(measured):F0} ありました。続けて向かいます。");
                        _remaining = measured;
                        _guessed = 0;
                        _odometer.Reset();
                        nearest = double.MaxValue;
                        progressAt = _pad.NowMilliseconds;
                        dashAt = progressAt + 500;
                        continue;
                    }

                    _log($"止まります（残り {distance:F0}、旗が消えてから {_flagMissing} 枚、結晶が見えなくなってから {_crystalMissing} 枚、見込みで数えた長さ {_guessed:F0}）。");
                    return true;
                }

                if (now >= logAt)
                {
                    logAt = now + 10000;
                    _log($"テラスタルまで残り {distance:F0}（ミニマップの旗: {(_flagMissing == 0 && _flagSeen > 0 ? "見えている" : "見えない")}、結晶: {(_crystalMissing == 0 && _crystalSeen > 0 ? "見えている" : "見えない")}）。");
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
                    ClimbAgain(now);
                    // 離れてから戻る分を、近づいたと数えられるようにする。
                    nearest = double.MaxValue;
                }

                if (Fly(now, distance, now <= detourUntil ? detour : _remaining, cancellationToken))
                {
                    walkingFrom = bumpedFrom = now;
                    _ride.Forget();
                    // 降りた後は、次のジャンプまで少し待つ。
                    jumpAt = now + 1500;
                    dashAt = long.MinValue / 2;
                    _pad.Wait(40, cancellationToken);
                    continue;
                }

                bool near = distance < SlowDistance && now > detourUntil;
                double speed = MinimapView.Length(_speed);
                bool readable = now - _measuredAt < 500;
                if (near || (readable && speed is < 3 or > WalkingSpeed))
                {
                    walkingFrom = now;
                }

                // 歩きに見えて、歩く速さで進んでいるか（速さを読めない所も含む）、ジャンプしても進めない時は、乗る。
                // 崖を登っている時も歩きに見えるが、少しずつ進むか、水平にほとんど動かない。
                bool onFoot = _ride.LooksRiding == false;
                bool walking = now - walkingFrom > (!onFoot ? WalkingTime : readable ? 1200 : 2500) && _ride.LooksRiding != true;
                bool blocked = onFoot && now > detourUntil && now - progressAt > StuckTime - 500;
                if ((walking || blocked) && now >= remountAt && remounts < MaxRemounts)
                {
                    _log(walking ? "歩きになっているので、ライドポケモンに乗ります。" : "歩きのまま進めないようなので、少し離れてからライドポケモンに乗ります。");
                    if (blocked && !walking)
                    {
                        // 崖に近すぎると「ここではライドできない」と出る。
                        Steer(_remaining * -1, 1, 0);
                        _pad.Wait(700, cancellationToken);
                    }

                    // 乗れた時は数えない。何度押しても乗れない所では、あきらめて進む。
                    remounts = _ride.Mount(_log, cancellationToken) == true ? 0 : remounts + 1;
                    _odometer.Reset();
                    _speed = default;
                    progressAt = walkingFrom = _pad.NowMilliseconds;
                    remountAt = progressAt + 5000;
                    dashAt = progressAt + 500;
                    jumpAt = progressAt + 1500;
                    continue;
                }

                // 乗っていて壁や段差に当たったら、次のジャンプを待たずに跳んで、はりついて登る。
                if (near || !readable || speed >= 2 || now < _airborneUntil)
                {
                    bumpedFrom = now;
                    climbing &= speed < 3.5 && readable;
                }
                else if (!climbing && !onFoot && now - bumpedFrom > 900 && now - jumpAt > 1500)
                {
                    climbing = true;
                    jumpAt = now;
                }

                ushort buttons = 0;
                if (!near)
                {
                    long sinceJump = now - jumpAt;
                    if (sinceJump >= JumpInterval && now >= _airborneUntil)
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

        private void Stop()
        {
            _push = default;
            _pad.Release();
        }

        /// <summary>direction（北が上）の向きへ進む。画面も同じ向きへ回す。</summary>
        private void Steer(Point2d direction, double strength, ushort buttons)
        {
            _push = direction * (strength / Math.Max(MinimapView.Length(direction), 1e-6));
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
            _message = FieldScreen.IsMessage(screen);
            if (_ring is { } ring)
            {
                _ring = Math.Max(ring, FlightRing.Measure(screen));
            }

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

            _ride.See(screen);
            _north = north;
            long now = _pad.NowMilliseconds;
            double seconds = Math.Clamp((now - _lastRead) / 1000.0, 0, 0.5);
            _lastRead = now;
            Point2d? anchor = null;
            if (found is { } seen)
            {
                Point2d mark = MinimapView.Turn(seen, north);
                anchor = MinimapView.Turn(new Point2d(mark.X, mark.Y + MinimapView.FlagAnchorY), -north);
            }

            Point2d? crystal = NearestCrystal(screen, north, anchor);
            if (read is null)
            {
                _odometer.Reset();
            }

            if (read is not null && _odometer.Update(screen, north) is { } moved)
            {
                _measuredAt = now;
                _remaining -= moved;
                _moved += moved;
                if (seconds > 0)
                {
                    _speed = _speed * 0.8 + moved * (0.2 / seconds);
                    _pace = _pace * 0.8 + MinimapView.Length(moved) * (0.2 / seconds);
                }
            }
            else
            {
                // 水の上など、模様が無くて測れない所。倒している向きへ、ふつうの速さで進んでいるとみなす。
                // 止まっていても近づいたことになるが、着く前に旗や結晶で直るか、マップで測り直す。
                _remaining -= _push * (UnmeasuredSpeed * seconds);
                _guessed += UnmeasuredSpeed * seconds * MinimapView.Length(_push);
            }

            _flagMissing = found is null ? _flagMissing + 1 : 0;
            _flagSeen += found is null ? 0 : 1;
            _crystalMissing = crystal is null ? _crystalMissing + 1 : 0;
            _crystalSeen += crystal is null ? 0 : 1;
            if (crystal is { } exact)
            {
                _remaining = exact;
                _guessed = 0;
            }
            else if (found is { } flag && anchor is { } pointed)
            {
                double length = MinimapView.Length(flag);
                // ふちの旗は向きだけを使う。長さは、少なくともふちの近くまではある。
                _guessed = length < MinimapView.EdgeRadius ? 0 : _guessed;
                _remaining = length < MinimapView.EdgeRadius
                    ? pointed
                    : flag * (Math.Max(MinimapView.Length(_remaining), MinimapView.EdgeDistance) / length);
            }

            return true;
        }

        /// <summary>目的地の結晶の印。旗が見えればその下のもの、着いて旗が消えた後は、残りの位置に一番近いもの。</summary>
        private Point2d? NearestCrystal(Mat screen, double north, Point2d? anchor)
        {
            if (Crystals is null || (anchor is null && (_crystalSeen == 0 || MinimapView.Length(_remaining) > 110)))
            {
                return null;
            }

            Point2d expected = anchor ?? _remaining;
            // 旗が無い間は動いた量の読み違いがたまるので、広めに探す。同じタイプの結晶がこれほど近くに並ぶことは無い。
            double limit = anchor is null ? 40 : 8;
            return Crystals(screen, north)
                .Where(at => MinimapView.Length(at - expected) <= limit)
                .OrderBy(at => MinimapView.Length(at - expected))
                .Select(at => (Point2d?)at)
                .FirstOrDefault();
        }

        /// <summary>フィールドの画面に戻るまで待つ。戻らなければ、戦闘かどうかを Interrupted に確かめてもらう。</summary>
        private void WaitForField(CancellationToken cancellationToken)
        {
            long start = _pad.NowMilliseconds, left = start, askAt = start + 2500;
            while (true)
            {
                if (Read(cancellationToken))
                {
                    _waited += _pad.NowMilliseconds - left;
                    return;
                }

                // 崖のそばで乗ろうとすると「ここではライドできない！」と出て、閉じるまで動けない。
                if (_message)
                {
                    _log("メッセージが出ているので、B で閉じます。");
                    Press(default, SwitchButton.B, PressTime, cancellationToken);
                    Stop();
                    _pad.Wait(600, cancellationToken);
                    continue;
                }

                // 戦闘の始まりの演出は数秒続き、コマンドが出るまでは戦闘と分からないので、くり返し確かめる。
                if (_pad.NowMilliseconds >= askAt)
                {
                    if (Interrupted?.Invoke(left, cancellationToken) == true)
                    {
                        start = _pad.NowMilliseconds;
                    }

                    askAt = _pad.NowMilliseconds + 1000;
                }

                if (_pad.NowMilliseconds - start > 30000)
                {
                    throw new NavigationException("フィールドの画面に戻らないので止めました。画面を確かめてください。");
                }

                _pad.Wait(150, cancellationToken);
            }
        }

        /// <summary>今の画面に、メッセージの窓が出ているか。</summary>
        private bool _message;

        /// <summary>乗っていなければ、ライドポケモンに乗る。画面で決まらなければ、＋を押す前と後の速さを比べて、速い方にする。</summary>
        private void EnsureRiding(CancellationToken cancellationToken)
        {
            long start = _pad.NowMilliseconds;
            _ride.Forget();
            while (_pad.NowMilliseconds - start < 1200)
            {
                if (!Read(cancellationToken))
                {
                    WaitForField(cancellationToken);
                    start = _pad.NowMilliseconds;
                }

                _pad.Wait(60, cancellationToken);
            }

            bool? riding = _ride.LooksRiding;
            if (riding == true)
            {
                _log("もうライドポケモンに乗っています。");
                return;
            }

            if (riding == false && _ride.Mount(_log, cancellationToken) == true)
            {
                return;
            }

            double before = MeasureSpeed(cancellationToken);
            if (before > WalkingSpeed + 0.5)
            {
                _log($"ライドポケモンに乗っています（速さ {before:F1}）。");
                return;
            }

            if (_ride.Mount(_log, cancellationToken) == true)
            {
                return;
            }

            double after = MeasureSpeed(cancellationToken);
            _log($"ライドポケモンに乗りました（速さ {before:F1} → {after:F1}）。");
            if (after < before * 0.8)
            {
                _log("乗っていたのに降りたようなので、乗り直します。");
                _ride.Toggle(cancellationToken);
            }
        }

        /// <summary>目的地へ少し進み、1 秒に動いた量（ミニマップの px）を返す。</summary>
        private double MeasureSpeed(CancellationToken cancellationToken)
        {
            if (!Read(cancellationToken))
            {
                WaitForField(cancellationToken);
            }

            double speed = MeasureSpeed(1, cancellationToken);
            if (speed <= WalkingSpeed + 0.5)
            {
                // 向きを変えている途中は、乗っていても遅い。
                speed = Math.Max(speed, MeasureSpeed(1, cancellationToken));
            }

            // 歩くより遅いのは、崖などに当たっている時。反対の向きへ動いて確かめる。
            return speed < 4 ? Math.Max(speed, MeasureSpeed(-1, cancellationToken)) : speed;
        }

        private double MeasureSpeed(int sign, CancellationToken cancellationToken)
        {
            long start = _pad.NowMilliseconds;
            long measureFrom = 0;
            Point2d from = default;
            double best = 0;
            while (_pad.NowMilliseconds - start < 1800)
            {
                Steer(_remaining * sign, 1, 0);
                _pad.Wait(40, cancellationToken);
                if (!Read(cancellationToken))
                {
                    Stop();
                    WaitForField(cancellationToken);
                    break;
                }

                long now = _pad.NowMilliseconds;
                if (measureFrom == 0 && now - start >= 800)
                {
                    measureFrom = now;
                    from = _moved;
                }
                else if (measureFrom > 0 && now - measureFrom >= 500)
                {
                    best = MinimapView.Length(_moved - from) * 1000 / (now - measureFrom);
                }
            }

            Stop();
            return best;
        }
    }
}
