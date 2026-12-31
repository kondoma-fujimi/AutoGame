using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using AutoGameApprication.EggHatching;
using AutoGameApprication.Navigation;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>見つけた色違いに近づいて戦闘を始め、手持ちの先頭のポケモンで捕まえる。</summary>
    public sealed class FieldCatcher : IDisposable
    {
        /// <summary>ほかのポケモンにぶつかった時などに、追い直す回数。</summary>
        private const int MaxChases = 6;

        private readonly FieldTarget _target;
        private readonly string _ball;
        private readonly FieldChaser _chaser;
        private readonly HatchStepRunner _steps;
        private readonly Action<string> _log;

        public FieldCatcher(FieldTarget target, string ball, SwitchController controller, LatestFrameCopier copyLatestFrame,
            TemplateVisionAnalyzer analyzer, GameSettings settings, GameControllerProfile? profile, Action<string> log)
        {
            _target = target;
            _ball = ball;
            _log = log;
            _chaser = new FieldChaser(target, controller, copyLatestFrame, log);
            _steps = new HatchStepRunner(controller, copyLatestFrame, analyzer, WindowsOcrLabelReader.Shared, settings, profile, log)
            {
                WantedPokemon = target.Name
            };
        }

        /// <summary>
        /// 捕まえたら true。普通の色の方にぶつかって捕まえることもあるので、捕まえた後も色違いが見えていれば追い直す。
        /// 決められない時は HatchStopException で止める。
        /// </summary>
        public bool Catch(CancellationToken cancellationToken)
        {
            bool caught = false;
            for (int chase = 1; chase <= MaxChases; chase++)
            {
                if (_chaser.Look(cancellationToken) is null)
                {
                    if (caught)
                    {
                        return true;
                    }

                    _log("色違いらしいポケモンが、今は見えません。少し待って見直します。");
                    cancellationToken.WaitHandle.WaitOne(1500);
                    cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }

                _log($"色違いらしい{_target.Name}に近づきます（{chase} 回目）。");
                if (_chaser.Chase(cancellationToken))
                {
                    caught |= _steps.CatchInBattle(_target.Name, _ball, cancellationToken);
                }
            }

            return caught;
        }

        public void Dispose() => _chaser.Dispose();
    }
}
