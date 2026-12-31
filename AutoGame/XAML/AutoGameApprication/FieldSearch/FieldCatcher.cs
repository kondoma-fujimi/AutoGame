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
            int missing = 0;
            for (int chase = 0; chase < MaxChases;)
            {
                if (_chaser.Look(cancellationToken) is null)
                {
                    // 開いたままの画面を閉じ、近くの別のポケモンにぶつかっていれば、相手の名前を見て逃げてから、まわりを見回す。
                    _log("色違いらしいポケモンが、今は見えません。フィールドの画面に戻して、まわりを見回します。");
                    caught |= _steps.CatchInBattle(_target.Name, _ball, cancellationToken);
                    if (!_chaser.LookAround(cancellationToken) && ++missing >= (caught ? 1 : 3))
                    {
                        break;
                    }

                    continue;
                }

                _log($"色違いらしい{_target.Name}に近づきます（{++chase} 回目）。");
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
