using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using AutoGameApprication.EggHatching;
using AutoGameApprication.Navigation;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>
    /// オージャの湖の「湖の小島」で、飛び直す → ピクニックでまわりのポケモンを入れ替える → 南の波打ちぎわへ歩く → 水面を見回す、をくり返す。
    /// 見張るのは FieldWatcher。ここは操作だけをする。
    /// </summary>
    public sealed class IslandPatrol
    {
        private const string Island = "湖の小島";

        /// <summary>続けてこの回数うまくいかなければ止める。</summary>
        private const int FailureLimit = 3;

        // 着いた直後の画面は東向き。南を向いて坂を下り、右へ回って波打ちぎわに立つ。
        private static readonly Move[] Walk =
        {
            Turn(950), Wait(200), Forward(5500), Turn(450), Wait(200), Forward(2000), Wait(300), Forward(1500)
        };

        // 左から右、右から左の 2 通りを交互に使う。
        private static readonly Move[][] Looks =
        {
            new[] { Wait(2500), Turn(-350), Wait(1800), Turn(-350), Wait(1800), Turn(-350), Wait(1800), Turn(1250), Wait(1800), Turn(200), Wait(1800) },
            new[] { Wait(2500), Turn(200), Wait(1800), Turn(-450), Wait(1800), Turn(-250), Wait(1800), Turn(-250), Wait(1800), Turn(-250), Wait(1800) }
        };

        private readonly SwitchController _controller;
        private readonly NavigationRunner _navigation;
        private readonly HatchStepRunner _steps;
        private readonly Action<string> _log;

        /// <param name="wanted">探しているポケモン。戦闘になった相手がこれなら、逃げずに止まる。</param>
        public IslandPatrol(SwitchController controller, LatestFrameCopier copyLatestFrame, TemplateVisionAnalyzer analyzer,
            GameSettings settings, GameControllerProfile? profile, string wanted, Action<string> log)
        {
            _controller = controller;
            _log = log;
            _navigation = new NavigationRunner(controller, copyLatestFrame, analyzer, settings.Navigation, profile, log);
            _steps = new HatchStepRunner(controller, copyLatestFrame, analyzer, WindowsOcrLabelReader.Shared, settings, profile, log)
            {
                WantedPokemon = wanted
            };
        }

        private readonly record struct Move(byte LeftY, byte RightX, int Milliseconds);

        private static Move Forward(int milliseconds) => new(0x00, 0x80, milliseconds);

        /// <summary>画面を右（マイナスなら左）へ回す。</summary>
        private static Move Turn(int milliseconds) => new(0x80, milliseconds > 0 ? (byte)0xFF : (byte)0x00, Math.Abs(milliseconds));

        private static Move Wait(int milliseconds) => new(0x80, 0x80, milliseconds);

        /// <param name="repeat">くり返す回数。0 なら止められるまで続ける。</param>
        /// <param name="onRound">1 回を始める時に、何回目かを渡して呼ぶ。</param>
        public void Run(int repeat, Action<int> onRound, CancellationToken cancellationToken)
        {
            if (!WindowsOcrLabelReader.Shared.IsAvailable)
            {
                throw new NavigationException("文字認識が使えないので、飛ぶ場所と戦闘を確かめられません。Windows に日本語の文字認識を入れてください。");
            }

            int failures = 0;
            for (int count = 1; repeat == 0 || count <= repeat; count++)
            {
                onRound(count);
                try
                {
                    Round(count, cancellationToken);
                    failures = 0;
                }
                catch (Exception exception) when (exception is NavigationException or HatchStepException and not HatchStopException)
                {
                    if (++failures >= FailureLimit)
                    {
                        throw new NavigationException($"{FailureLimit} 回続けてうまくいきませんでした。{exception.Message}");
                    }

                    _log($"{count} 回目は途中でやめて、次の回へ進みます: {exception.Message}");
                    _steps.ReturnToField(cancellationToken);
                }
            }
        }

        private void Round(int count, CancellationToken cancellationToken)
        {
            _steps.HandleBattle(cancellationToken);
            _navigation.FlyToNearby(Island, cancellationToken);
            // 飛ぶだけでは前のポケモンが残ることがある。
            _steps.RefreshFieldPokemon(cancellationToken);
            Play(Walk, cancellationToken);
            if (_steps.HandleBattle(cancellationToken))
            {
                // 途中で止められて場所がずれているので、見回さずに飛び直す。
                return;
            }

            Play(Looks[count % Looks.Length], cancellationToken);
        }

        private void Play(Move[] moves, CancellationToken cancellationToken)
        {
            try
            {
                foreach (Move move in moves)
                {
                    _controller.SendAutomaticReport(0, leftY: move.LeftY, rightX: move.RightX);
                    cancellationToken.WaitHandle.WaitOne(move.Milliseconds);
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                _controller.ReleaseAutomaticInputs();
            }
        }
    }
}
