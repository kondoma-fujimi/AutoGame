using System.Diagnostics;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.BlueberryQuests;
using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <param name="SawIntro">戦闘の始まりを見ていたか。false なら、色違いではないと言い切れない。</param>
    /// <param name="LooksShiny">色違いの時だけ出る、黄色い星の演出が見えたか。</param>
    public readonly record struct Encounter(bool SawIntro, bool LooksShiny);

    /// <summary>
    /// 操作とは別のスレッドで画面を見続け、戦闘の始まりの演出で相手が色違いかを見分けておく。
    /// 演出は 1 秒足らずで、操作の側が戦闘に気づいた時には終わっているため。
    /// </summary>
    public sealed class EncounterMonitor : IDisposable
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

        private readonly LatestFrameCopier _copyLatestFrame;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _task;
        private readonly object _gate = new();
        private Encounter _current;

        public EncounterMonitor(LatestFrameCopier copyLatestFrame)
        {
            _copyLatestFrame = copyLatestFrame;
            _task = Task.Run(Watch);
        }

        /// <summary>今の戦闘の相手。戦闘のコマンドが出てから見る。</summary>
        public Encounter Current
        {
            get
            {
                lock (_gate)
                {
                    return _current;
                }
            }
        }

        private void Watch()
        {
            try
            {
                var watcher = new EncounterWatcher();
                var clock = Stopwatch.StartNew();
                long lastFrame = 0;
                while (!_stop.IsCancellationRequested)
                {
                    if (_copyLatestFrame(ref lastFrame, out Mat? frame) && frame is not null)
                    {
                        long now = clock.ElapsedMilliseconds;
                        using (frame)
                        {
                            using Mat small = BoxScreenVision.ToBase(frame);
                            watcher.Add(small, now);
                        }

                        Set(new Encounter(watcher.SawIntro, watcher.LooksShiny));
                    }

                    _stop.Token.WaitHandle.WaitOne(Interval);
                }
            }
            catch (Exception exception)
            {
                // 見分けられないだけなので、操作は続ける。戦闘になったら、分からないものとして止まる。
                AppLog.Write($"[色違い探し] 戦闘の始まりを見張れなくなりました: {exception.Message}");
                Set(default);
            }
        }

        private void Set(Encounter value)
        {
            lock (_gate)
            {
                _current = value;
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _task.Wait(TimeSpan.FromSeconds(3));
            _stop.Dispose();
        }
    }
}
