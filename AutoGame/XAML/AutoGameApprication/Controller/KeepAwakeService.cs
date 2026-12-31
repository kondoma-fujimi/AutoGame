namespace AutoGameApprication.Controller
{
    /// <summary>
    /// スリープ防止。コントローラーへの入力が 10 分なければ、右スティックを右 50ms・左 50ms 倒して、Switch がスリープしないようにする。
    /// - Manual でつないだ時から数え始め、つながっている間だけ動く（アプリが前面になくても、ほかの窓が重なっていても動く）。
    /// - 何かを操作するたびに 10 分数え直す。Manual の操作も、自動操作（孵化・移動・ステップ実行など）も同じに数える。
    /// - 自動操作中の待ち時間も、10 分何も送っていなければ動かす。ボタンやスティックを押している最中には動かさない。
    /// - フィールドでは視点が少し動いて戻るだけで、主人公やメニューのカーソルは動かさない。
    /// - 画面の処理とは別のスレッドで動くので、確認の窓が開いたままでも、画面が固まっていても止まらない。
    /// </summary>
    public sealed class KeepAwakeService : IDisposable
    {
        private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

        private readonly Func<SwitchController?> _controller;
        private readonly Timer _timer;
        private int _checking;
        private long _nextAt;

        /// <param name="controller">Manual で接続中のコントローラー。未接続なら null。画面とは別のスレッドから呼ぶ。</param>
        public KeepAwakeService(Func<SwitchController?> controller)
        {
            _controller = controller;
            _timer = new Timer(_ => Check());
        }

        public bool IsEnabled { get; private set; }

        public void SetEnabled(bool enabled)
        {
            if (IsEnabled == enabled)
            {
                return;
            }

            IsEnabled = enabled;
            if (enabled)
            {
                Restart();
                SwitchController.AnyReportSent += OnReportSent;
                _timer.Change(CheckInterval, CheckInterval);
                AppLog.Write($"スリープ防止をオンにしました（Manual でつないでいる間、操作が {IdleLimit.TotalMinutes:0} 分なければ右スティックを少し倒します）。");
            }
            else
            {
                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                SwitchController.AnyReportSent -= OnReportSent;
                AppLog.Write("スリープ防止をオフにしました。");
            }
        }

        public void Dispose()
        {
            _timer.Dispose();
            SwitchController.AnyReportSent -= OnReportSent;
        }

        private void Restart() => Interlocked.Exchange(ref _nextAt, Environment.TickCount64 + (long)IdleLimit.TotalMilliseconds);

        /// <summary>Manual の「何も押していない」レポートは 20ms ごとに送られ続けるので、操作とは数えない。</summary>
        private void OnReportSent(object? sender, ControllerReportEventArgs e)
        {
            if (e.Report is { } report && (e.IsAutomatic || !SwitchController.IsNeutral(report)))
            {
                Restart();
            }
        }

        private void Check()
        {
            if (Interlocked.Exchange(ref _checking, 1) == 1)
            {
                return;
            }

            try
            {
                if (_controller() is not { } controller)
                {
                    Restart();
                }
                else if (Environment.TickCount64 >= Interlocked.Read(ref _nextAt) && controller.TryNudgeRightStick())
                {
                    Restart();
                    AppLog.Write("スリープ防止のため、右スティックを右・左に少し倒しました。");
                }
            }
            catch (Exception exception)
            {
                Interlocked.Exchange(ref _nextAt, Environment.TickCount64 + (long)RetryInterval.TotalMilliseconds);
                AppLog.Write($"スリープ防止の入力を送れませんでした（{RetryInterval.TotalMinutes:0} 分後にやり直します）: {exception.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _checking, 0);
            }
        }
    }
}
