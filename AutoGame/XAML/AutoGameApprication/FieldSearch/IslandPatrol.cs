using System.Diagnostics;
using System.IO;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using AutoGameApprication.EggHatching;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>
    /// オージャの湖の「湖の小島」で、ピクニックでまわりのポケモンを入れ替える → 波打ちぎわへ歩く → 水面を見回す → ピクニックを開ける所へもどる、をくり返す。
    /// 波打ちぎわはせまくてピクニックを開けないので、少し陸の所との間を往復する。場所はミニマップで確かめながら歩く。飛び直すのは、離れた所にいる時だけ。
    /// 見張るのは FieldWatcher。ここは操作だけをする。
    /// </summary>
    public sealed class IslandPatrol : IDisposable
    {
        private const string Island = "湖の小島";

        /// <summary>続けてこの回数うまくいかなければ止める。</summary>
        private const int FailureLimit = 3;

        /// <summary>ピクニックを開ける所と、水面を見回す波打ちぎわ（lake_island.png の座標）。</summary>
        private static readonly (double X, double Y) PicnicSpot = (-12.4, 16.9), Shore = (-11.0, 20.3);

        /// <summary>飛んで着いた所から坂を下りる道。</summary>
        private static readonly (double X, double Y)[] WayDown = { (-0.5, 8), (-4, 14) };

        /// <summary>この近さなら、飛び直さずに歩く。</summary>
        private const double WalkingRange = 9;

        /// <summary>見回す向き（ミニマップの「N」が画面の上から何度か）。水のある南西から南東まで。往復で逆の順にする。</summary>
        private static readonly double[] LookNorth = { 120, 160, 200, 235 };

        private const int LookMilliseconds = 1800;

        private readonly SwitchController _controller;
        private readonly NavigationRunner _navigation;
        private readonly HatchStepRunner _steps;
        private readonly Action<string> _log;
        private readonly LatestFrameCopier _copyLatestFrame;
        private readonly MinimapLocator _locator = new(Path.Combine(MinimapLocator.FolderPath, "lake_island.png"));
        private long _lastFrame;
        private bool _mustFly;

        /// <param name="wanted">探しているポケモン。戦闘になった相手がこれなら、逃げずに止まる。</param>
        /// <param name="encounters">戦闘の相手が色違いかを見分けるもの。色違いなら、ほかの種類でも逃げない。</param>
        /// <param name="ball">色違いに投げるボール。null なら捕まえずに止まる。</param>
        public IslandPatrol(SwitchController controller, LatestFrameCopier copyLatestFrame, TemplateVisionAnalyzer analyzer,
            GameSettings settings, GameControllerProfile? profile, string wanted, EncounterMonitor encounters, string? ball, Action<string> shinyMet, Action<string> log)
        {
            _controller = controller;
            _copyLatestFrame = copyLatestFrame;
            _log = log;
            _navigation = new NavigationRunner(controller, copyLatestFrame, analyzer, settings.Navigation, profile, log);
            _steps = new HatchStepRunner(controller, copyLatestFrame, analyzer, WindowsOcrLabelReader.Shared, settings, profile, log)
            {
                WantedPokemon = wanted,
                OpponentLook = () => encounters.Current,
                ShinyBall = ball,
                ShinyMet = shinyMet
            };
        }

        /// <param name="repeat">くり返す回数。0 なら止められるまで続ける。</param>
        /// <param name="onRound">1 回を始める時に、何回目かを渡して呼ぶ。</param>
        /// <param name="stopRequested">切りのいい所（1 回が終わって、水の中でも戦闘中でもない時）で終わるよう頼まれているか。</param>
        public void Run(int repeat, Action<int> onRound, Func<bool> stopRequested, CancellationToken cancellationToken)
        {
            if (!WindowsOcrLabelReader.Shared.IsAvailable)
            {
                throw new NavigationException("文字認識が使えないので、飛ぶ場所と戦闘を確かめられません。Windows に日本語の文字認識を入れてください。");
            }

            int failures = 0;
            for (int count = 1; repeat == 0 || count <= repeat; count++)
            {
                if (count > 1 && failures == 0 && !_inWater && stopRequested())
                {
                    if (!_steps.HandleBattle(cancellationToken))
                    {
                        return;
                    }

                    _inWater = true;
                }

                onRound(count);
                try
                {
                    Round(count, cancellationToken);
                    failures = 0;
                }
                catch (Exception exception) when (exception is NavigationException or HatchStepException and not HatchStopException)
                {
                    if (_steps.HandleStartingBattle(cancellationToken))
                    {
                        _log($"{count} 回目は途中で戦闘になったので、次の回へ進みます。失敗には数えません。");
                        _inWater = true;
                        continue;
                    }

                    if (++failures >= FailureLimit)
                    {
                        throw new NavigationException($"{FailureLimit} 回続けてうまくいきませんでした。{exception.Message}");
                    }

                    _log($"{count} 回目は途中でやめて、次の回へ進みます: {exception.Message}");
                    // 1 回目は歩いて直す。続けてうまくいかなければ飛び直す。
                    _mustFly = failures >= 2;
                    _steps.ReturnToField(cancellationToken);
                    // 水の中に残っていると飛べないので、先に岸に上がる。
                    _inWater = true;
                }
            }
        }

        /// <summary>手持ちを上から names の順にそろえる。空なら今の手持ちのまま。</summary>
        public void PrepareParty(IReadOnlyList<string> names, CancellationToken cancellationToken)
        {
            _steps.CloseLeftoverScreen(cancellationToken);
            _steps.ArrangeParty(names, cancellationToken);
        }

        public void Dispose() => _locator.Dispose();

        /// <summary>水の中に残っているかもしれない。</summary>
        private bool _inWater;

        private void Round(int count, CancellationToken cancellationToken)
        {
            _steps.HandleBattle(cancellationToken);
            if (_inWater)
            {
                _steps.ClimbOutOfWater(cancellationToken);
                _inWater = false;
            }

            if (_mustFly || Locate(cancellationToken) is not { } here ||
                Math.Min(here.DistanceTo(PicnicSpot.X, PicnicSpot.Y), here.DistanceTo(Shore.X, Shore.Y)) > WalkingRange)
            {
                _log("小島へ飛んでから歩きます。");
                FlyToIsland(cancellationToken);
                _mustFly = false;
                foreach ((double x, double y) in WayDown)
                {
                    WalkTo(x, y, 1.5, cancellationToken);
                }

                WalkTo(Shore.X, Shore.Y, 1, cancellationToken);
            }

            WalkTo(PicnicSpot.X, PicnicSpot.Y, 0.7, cancellationToken);
            _steps.RefreshFieldPokemon(cancellationToken);
            WalkTo(Shore.X, Shore.Y, 0.7, cancellationToken);
            foreach (double north in count % 2 == 0 ? LookNorth : LookNorth.Reverse())
            {
                TurnTo(north, cancellationToken);
                Sleep(LookMilliseconds, cancellationToken);
            }
        }

        /// <summary>近くにいれば札で確かめて飛び、離れていれば（町など）プロジェクトの地図の座標で向かう。</summary>
        private void FlyToIsland(CancellationToken cancellationToken)
        {
            try
            {
                _navigation.FlyToNearby(Island, cancellationToken);
            }
            catch (NavigationException)
            {
                _log("近くに小島の札がないので、地図の座標で向かいます。");
                _navigation.FlyTo(new MapDestination { Name = Island }, cancellationToken);
            }
        }

        /// <summary>
        /// 場所を見ながら、スティックを目的地の方へ倒して歩く。画面の向きは変えなくてよい。
        /// 進めない時とミニマップが消えた時（戦闘など）は NavigationException。
        /// </summary>
        private void WalkTo(double x, double y, double tolerance, CancellationToken cancellationToken)
        {
            try
            {
                double nearest = double.MaxValue;
                var progress = Stopwatch.StartNew();
                while (true)
                {
                    if (Locate(cancellationToken) is not { } here)
                    {
                        _controller.ReleaseAutomaticInputs();
                        throw new NavigationException("歩いている途中で、今の場所が分からなくなりました。");
                    }

                    double distance = here.DistanceTo(x, y);
                    if (distance <= tolerance)
                    {
                        return;
                    }

                    if (distance < nearest - 0.3)
                    {
                        nearest = distance;
                        progress.Restart();
                    }
                    else if (progress.ElapsedMilliseconds > 5000)
                    {
                        throw new NavigationException($"歩いても目的の場所に近づきません（残り {distance:F1}）。");
                    }

                    double angle = Math.Atan2(x - here.X, here.Y - y) + here.North * Math.PI / 180;
                    // 近くでは歩く速さにして、行きすぎて水に入らないようにする。
                    double tilt = distance > 3 ? 127 : 75;
                    _controller.SendAutomaticReport(0, leftX: (byte)(128 + tilt * Math.Sin(angle)), leftY: (byte)(128 - tilt * Math.Cos(angle)));
                    Sleep(60, cancellationToken);
                }
            }
            finally
            {
                _controller.ReleaseAutomaticInputs();
                Sleep(150, cancellationToken);
            }
        }

        /// <summary>ミニマップの「N」が画面の上から north 度になるまで、画面を回す。</summary>
        private void TurnTo(double north, CancellationToken cancellationToken)
        {
            try
            {
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    if (Locate(cancellationToken) is not { } here)
                    {
                        throw new NavigationException("見回している途中で、今の場所が分からなくなりました。");
                    }

                    double difference = (north - here.North + 540) % 360 - 180;
                    if (Math.Abs(difference) < 8)
                    {
                        return;
                    }

                    // 右へ回すと「N」は左へ動く。1 秒に約 95 度。
                    _controller.SendAutomaticReport(0, rightX: difference < 0 ? (byte)0xFF : (byte)0x00);
                    Sleep((int)Math.Max(60, Math.Abs(difference) * 1000 / 95), cancellationToken);
                    _controller.ReleaseAutomaticInputs();
                    Sleep(250, cancellationToken);
                }
            }
            finally
            {
                _controller.ReleaseAutomaticInputs();
            }
        }

        /// <summary>今の場所。画面の切り替わりなどで読めない時は、少し待って読み直す。</summary>
        private MapPosition? Locate(CancellationToken cancellationToken)
        {
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 1500; Sleep(20, cancellationToken))
            {
                if (_copyLatestFrame(ref _lastFrame, out Mat? frame) && frame is not null)
                {
                    using (frame)
                    {
                        if (_locator.Locate(frame) is { } position)
                        {
                            return position;
                        }
                    }

                    _controller.ReleaseAutomaticInputs();
                }
            }

            return null;
        }

        private static void Sleep(int milliseconds, CancellationToken cancellationToken)
        {
            cancellationToken.WaitHandle.WaitOne(milliseconds);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
