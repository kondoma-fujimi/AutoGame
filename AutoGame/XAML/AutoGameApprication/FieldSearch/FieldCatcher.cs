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
        private const int MaxChases = 20;

        /// <summary>見えていた方へ進んでは見回すことを、あきらめるまでの回数。</summary>
        private const int MaxMissing = 5;

        /// <summary>追う前に、ゲームのレポートを書けたか。</summary>
        public bool ReportWritten { get; private set; }

        /// <summary>追う間に戦闘になった、別の色違いの結果の文。</summary>
        public string OtherShinies => string.Concat(_steps.OtherShinies);

        private readonly FieldTarget _target;
        private readonly string _ball;
        private readonly FieldChaser _chaser;
        private readonly HatchStepRunner _steps;
        private readonly Action<string> _log;

        public FieldCatcher(FieldTarget target, string ball, SwitchController controller, LatestFrameCopier copyLatestFrame,
            TemplateVisionAnalyzer analyzer, GameSettings settings, GameControllerProfile? profile, EncounterMonitor encounters, Action<string> shinyMet, Action<string> log)
        {
            _target = target;
            _ball = ball;
            _log = log;
            _chaser = new FieldChaser(target, controller, copyLatestFrame, log);
            _steps = new HatchStepRunner(controller, copyLatestFrame, analyzer, WindowsOcrLabelReader.Shared, settings, profile, log)
            {
                WantedPokemon = target.Name,
                OpponentLook = () => encounters.Current,
                ShinyBall = ball,
                ShinyMet = shinyMet
            };
        }

        /// <summary>
        /// 捕まえたら true。普通の色の方にぶつかって捕まえることもあるので、捕まえた後も色違いが見えていれば追い直す。
        /// 決められない時は HatchStopException で止める。
        /// そらをとぶやピクニックはポケモンが入れ替わるので使わず、見えない時も、見えた方へ湖を進みながら探す。
        /// </summary>
        /// <param name="position">見えた場所（画面の左端が 0、右端が 1）。</param>
        public bool Catch(double position, CancellationToken cancellationToken)
        {
            _chaser.Face(position, cancellationToken);
            // 取り逃した時に、ゲームを再起動してここからやり直せるように、追う前に書く。この後は、捕まえられなくても書かない。
            ReportWritten = _steps.WriteReport(cancellationToken);
            _log(ReportWritten ? "レポートを書きました。" : "レポートは書けませんでした。そのまま追います。");
            bool caught = false;
            int missing = 0;
            for (int chase = 0; chase < MaxChases;)
            {
                if (_chaser.Look(cancellationToken) is null)
                {
                    // 開いたままの画面を閉じ、近くの別のポケモンにぶつかっていれば、相手の名前を見て逃げてから、まわりを見回す。
                    _log("色違いらしいポケモンが、今は見えません。フィールドの画面に戻して、まわりを見回します。");
                    caught |= _steps.CatchInBattle(_target.Name, _ball, cancellationToken);
                    if (_chaser.LookAround(cancellationToken))
                    {
                        continue;
                    }

                    if (++missing >= (caught ? 1 : MaxMissing))
                    {
                        break;
                    }

                    // 1 周見回すと元の向きに戻るので、見えていた方へ進んで、そこからまた探す。
                    _log($"見えていた方へ進んで探します（{missing} 回目）。");
                    if (_chaser.Chase(cancellationToken))
                    {
                        caught |= _steps.CatchInBattle(_target.Name, _ball, cancellationToken);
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
