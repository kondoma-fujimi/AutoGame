using System.Diagnostics;

namespace AutoGameApprication.Navigation
{
    /// <summary>
    /// Manual 操作（キーボード）でコントローラーへ送ったレポートを記録し、ルートにする。
    /// 同じ入力が続く間は 1 ステップにまとめ、その長さ（ミリ秒）を持たせる。
    /// SwitchController.ManualReportSent（UI スレッド）から呼ばれる。
    /// </summary>
    public sealed class RouteRecorder : IDisposable
    {
        private readonly SwitchController _controller;
        private readonly List<RouteStep> _steps = new();
        private readonly Stopwatch _clock = new();
        private byte[]? _currentReport;
        private long _currentStart;
        private bool _stopped;

        public RouteRecorder(SwitchController controller)
        {
            _controller = controller;
            _controller.ManualReportSent += OnReport;
            _clock.Start();
        }

        /// <summary>今までに記録したステップ数（表示用）。</summary>
        public int StepCount => _steps.Count + (_currentReport is null ? 0 : 1);

        public TimeSpan Elapsed => _clock.Elapsed;

        private void OnReport(object? sender, byte[] report)
        {
            if (_stopped)
            {
                return;
            }

            long now = _clock.ElapsedMilliseconds;
            if (_currentReport is null)
            {
                _currentReport = report;
                _currentStart = now;
                return;
            }

            if (_currentReport.AsSpan().SequenceEqual(report))
            {
                return;
            }

            CloseCurrent(now);
            _currentReport = report;
            _currentStart = now;
        }

        private void CloseCurrent(long now)
        {
            if (_currentReport is null)
            {
                return;
            }

            int duration = (int)(now - _currentStart);
            if (duration > 0)
            {
                _steps.Add(RouteStep.FromReport(_currentReport, duration));
            }

            _currentReport = null;
        }

        /// <summary>今の時点にチェックポイントを入れる（それまでの入力を区切る）。</summary>
        public void AddCheckpoint(RouteStep checkpoint)
        {
            long now = _clock.ElapsedMilliseconds;
            byte[]? current = _currentReport;
            CloseCurrent(now);
            _steps.Add(checkpoint);
            if (current is not null)
            {
                _currentReport = current;
                _currentStart = now;
            }
        }

        /// <summary>記録を終えてステップを返す。最初と最後の「何も押していない」時間は除く。</summary>
        public List<RouteStep> Stop()
        {
            if (!_stopped)
            {
                CloseCurrent(_clock.ElapsedMilliseconds);
                _stopped = true;
                _controller.ManualReportSent -= OnReport;
            }

            var steps = new List<RouteStep>(_steps);
            while (steps.Count > 0 && steps[0].Kind == RouteStepKind.Input && steps[0].IsNeutral)
            {
                steps.RemoveAt(0);
            }

            while (steps.Count > 0 && steps[^1].Kind == RouteStepKind.Input && steps[^1].IsNeutral)
            {
                steps.RemoveAt(steps.Count - 1);
            }

            return steps;
        }

        public void Dispose()
        {
            if (!_stopped)
            {
                _stopped = true;
                _controller.ManualReportSent -= OnReport;
            }
        }
    }
}
