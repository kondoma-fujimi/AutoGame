using System.Diagnostics;
using AutoGameApprication.Automation;
using AutoGameApprication.Controller;
using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>
    /// 見えているポケモンが画面の真ん中に来るように向きを直しながら近づき、ぶつかって戦闘を始める。
    /// 水に入るとライドポケモンに乗るので、そのまま泳いで追う。
    /// </summary>
    public sealed class FieldChaser : IDisposable
    {
        /// <summary>画面の横幅に映る角度。</summary>
        private const double ViewDegrees = 62;

        /// <summary>右スティックをいっぱいに倒した時に、1 秒で回る角度。</summary>
        private const double TurnSpeed = 95;

        private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

        private readonly SwitchController _controller;
        private readonly LatestFrameCopier _copyLatestFrame;
        private readonly FieldDetector _detector;
        private readonly Action<string> _log;
        private long _lastFrame;

        public FieldChaser(FieldTarget target, SwitchController controller, LatestFrameCopier copyLatestFrame, Action<string> log)
        {
            _controller = controller;
            _copyLatestFrame = copyLatestFrame;
            _detector = new FieldDetector(target);
            _log = log;
        }

        /// <summary>画面のその場所にいたポケモンが真ん中に来るように、向きを変える。</summary>
        public void Face(double position, CancellationToken cancellationToken) => Turn((position - 0.5) * ViewDegrees, cancellationToken);

        /// <summary>角度の分だけ向きを変えて、画面が落ち着くまで待つ。プラスが右。</summary>
        private void Turn(double degrees, CancellationToken cancellationToken)
        {
            try
            {
                _controller.SendAutomaticReport(0, rightX: (byte)(degrees > 0 ? 0xFF : 0));
                cancellationToken.WaitHandle.WaitOne((int)(Math.Abs(degrees) * 1000 / TurnSpeed));
            }
            finally
            {
                _controller.ReleaseAutomaticInputs();
            }

            cancellationToken.WaitHandle.WaitOne(250);
        }

        /// <summary>今見えている色違いらしいポケモンのうち、いちばん近い（大きく映っている）もの。</summary>
        public Rect? Look(CancellationToken cancellationToken)
        {
            for (int i = 0; i < 8; i++)
            {
                if (Read(cancellationToken) is { OnField: true } view && Nearest(view.Found) is { } box)
                {
                    return box;
                }
            }

            return null;
        }

        /// <summary>画面の向きを少しずつ変えて 1 周見回し、色違いらしいポケモンが見えた所で止める。戦闘などになったら、その時点で false。</summary>
        public bool LookAround(CancellationToken cancellationToken)
        {
            const double step = 45;
            for (double turned = 0; turned < 360; turned += step)
            {
                if (Look(cancellationToken) is not null)
                {
                    return true;
                }

                if (Read(cancellationToken) is not { OnField: true })
                {
                    return false;
                }

                Turn(step, cancellationToken);
            }

            return false;
        }

        /// <summary>追いかける。フィールドの画面でなくなったら（戦闘など）true、見失うか時間切れなら false。</summary>
        public bool Chase(CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            var unseen = Stopwatch.StartNew();
            var offField = new Stopwatch();
            Rect? last = null;
            try
            {
                while (clock.Elapsed < TimeLimit)
                {
                    if (Read(cancellationToken) is not { } view)
                    {
                        continue;
                    }

                    if (!view.OnField)
                    {
                        _controller.ReleaseAutomaticInputs();
                        offField.Start();
                        if (offField.ElapsedMilliseconds > 1500)
                        {
                            return true;
                        }

                        continue;
                    }

                    offField.Reset();
                    Rect? box = last is { } previous ? Follow(view.Found, previous, view.Width) : Nearest(view.Found);
                    if (box is { } seen)
                    {
                        last = seen;
                        unseen.Restart();
                        double angle = (FieldScreen.Position(seen, view.Width) - 0.5) * ViewDegrees;
                        // 0.4 秒で真ん中に来る速さ。大きくずれている間は、回ることを先にする。
                        double turn = Math.Clamp(angle / 0.4 / TurnSpeed, -1, 1);
                        double forward = Math.Abs(angle) > 20 ? 0.4 : 1;
                        _controller.SendAutomaticReport(0, leftY: (byte)(128 - 127 * forward), rightX: (byte)(128 + 127 * turn));
                    }
                    else if (unseen.ElapsedMilliseconds > 3000)
                    {
                        _log("追いかけていたポケモンを見失いました。");
                        return false;
                    }
                    else
                    {
                        // 近づくと主人公に隠れて見えなくなるので、少しの間はまっすぐ進む。
                        _controller.SendAutomaticReport(0, leftY: 0);
                    }
                }

                _log("追いかけましたが、時間内にぶつかれませんでした。");
                return false;
            }
            finally
            {
                _controller.ReleaseAutomaticInputs();
            }
        }

        private static Rect? Nearest(IEnumerable<FieldDetection> found) =>
            found.Where(item => item.LooksShiny).OrderByDescending(item => item.Box.Width * item.Box.Height).Select(item => (Rect?)item.Box).FirstOrDefault();

        /// <summary>前に見えた場所に近いもの。ほかの 1 匹へ目移りしないように、離れたものは選ばない。</summary>
        private static Rect? Follow(IEnumerable<FieldDetection> found, Rect last, int width) =>
            found.Select(item => (item.Box, item.LooksShiny, Distance: Math.Abs(item.Box.X + item.Box.Width / 2 - last.X - last.Width / 2) + Math.Abs(item.Box.Y + item.Box.Height / 2 - last.Y - last.Height / 2)))
                // 向きによっては色違いと分からない時がある。その時は、すぐ近くのものだけを同じポケモンとみなす。
                .Where(item => item.Distance < (item.LooksShiny ? width / 4 : width / 12))
                .OrderByDescending(item => item.LooksShiny)
                .ThenBy(item => item.Distance)
                .Select(item => (Rect?)item.Box)
                .FirstOrDefault();

        private View? Read(CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_copyLatestFrame(ref _lastFrame, out Mat? frame) && frame is not null)
                {
                    using (frame)
                    {
                        bool onField = FieldScreen.Prepare(frame);
                        return new View(onField, frame.Width, onField ? _detector.Detect(frame) : new List<FieldDetection>());
                    }
                }

                cancellationToken.WaitHandle.WaitOne(10);
            }
        }

        public void Dispose() => _detector.Dispose();

        private sealed record View(bool OnField, int Width, List<FieldDetection> Found);
    }
}
