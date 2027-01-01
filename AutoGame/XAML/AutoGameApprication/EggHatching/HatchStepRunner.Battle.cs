using System.Diagnostics;
using AutoGameApprication.Controller;
using AutoGameApprication.FieldSearch;
using AutoGameApprication.Automation.Vision;
using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    /// <summary>野生のポケモンを捕まえる。みねうちで HP を減らし、キノコのほうしで眠らせてから、ボールを投げる。</summary>
    public sealed partial class HatchStepRunner
    {
        private const string WeakenMove = "みねうち";
        private const string SleepMove = "キノコのほうし";

        /// <summary>これより多く残っていれば、HP を減らす。</summary>
        private const double WeakEnough = 0.05;

        /// <summary>自分の HP がこれ以下なら、回復アイテムを使う。</summary>
        private const double HealBelow = 0.5;

        /// <summary>使ってよい回復アイテム。バッグで上にあるものから使う。</summary>
        private static readonly string[] HealItems = ["すごいキズぐすり", "まんたんのくすり", "かいふくのくすり"];

        private const int MaxWeakenTurns = 10;
        private const int MaxTurns = 60;

        /// <summary>続けてこの回数眠らなければ、眠らせずにボールを投げる。</summary>
        private const int MaxSleepTurns = 4;

        private static readonly Rect FightCommand = new(1110, 474, 120, 36);
        private static readonly Rect BagCommand = new(1110, 590, 120, 36);

        /// <summary>バッグの画面の右に出る、選んでいる道具の名前。</summary>
        private static readonly Rect ItemNameArea = new(756, 358, 300, 38);
        private static readonly Rect BallNameArea = new(480, 492, 310, 38);

        /// <summary>戦闘でボールを投げた回数。</summary>
        public int BallsThrown { get; private set; }

        /// <summary>
        /// 戦闘中の相手が wanted なら捕まえて true。ほかのポケモンなら逃げて false（色違いなら捕まえて、OtherShinies に結果を足して false）。
        /// 戦闘中でなければ false。決められない時は、逃げずに HatchStopException で止める。
        /// </summary>
        public bool CatchInBattle(string wanted, string ball, CancellationToken cancellationToken)
        {
            if (!WaitForCommand(TimeSpan.FromSeconds(30), cancellationToken))
            {
                return false;
            }

            Encounter? look = OpponentLook?.Invoke();
            if (look is { LooksShiny: true })
            {
                string name = ReadOpponentName(wanted, cancellationToken) ?? "ポケモン";
                if (name != wanted)
                {
                    _otherShinies.Add(CatchShinyOpponent(name, ball, cancellationToken));
                    return false;
                }
            }
            else if (!IsOpponent(wanted, cancellationToken))
            {
                StopIfUnseen(look);
                EscapeBattle(cancellationToken);
                return false;
            }

            return Capture(wanted, ball, cancellationToken);
        }

        private readonly List<string> _otherShinies = new();

        /// <summary>wanted を追う間に戦闘になった、別の色違いの結果の文。</summary>
        public IReadOnlyList<string> OtherShinies => _otherShinies;

        /// <summary>戦闘中の相手を捕まえる。捕まえる前に戦闘が終わったら false。</summary>
        private bool Capture(string name, string ball, CancellationToken cancellationToken)
        {
            int weakened = 0, sleepless = 0;
            bool thrown = false;
            for (int turn = 1; turn <= MaxTurns; turn++)
            {
                BattleState state = ReadBattle(cancellationToken);
                _log($"戦闘 {turn} 回目: 相手のHP {state.EnemyHp:P0}{(state.EnemyAsleep ? "・眠っている" : string.Empty)}、自分のHP {state.OwnHp:P0}。");
                thrown = false;
                if (state.OwnHp <= HealBelow)
                {
                    Heal(cancellationToken);
                }
                else if (state.EnemyHp > WeakEnough && weakened < MaxWeakenTurns)
                {
                    weakened++;
                    UseMove(WeakenMove, cancellationToken);
                }
                else if (!state.EnemyAsleep && sleepless < MaxSleepTurns)
                {
                    // くさタイプなど、眠らない相手もいる。
                    sleepless++;
                    UseMove(SleepMove, cancellationToken);
                }
                else
                {
                    sleepless = state.EnemyAsleep ? 0 : sleepless;
                    ThrowBall(ball, cancellationToken);
                    thrown = true;
                }

                if (!WaitForCommand(TimeSpan.FromSeconds(40), cancellationToken, sameBattle: true))
                {
                    _log(thrown ? $"{name}を捕まえました（この実行で投げたボール {BallsThrown} 個）。" : "捕まえる前に戦闘が終わりました。");
                    return thrown;
                }
            }

            throw new HatchStopException("なかなか捕まえられないので、逃げずに止めました。画面を確かめてください。");
        }

        /// <summary>
        /// 戦闘のコマンドが出るまで待つ。フィールドに戻ったら false。
        /// sameBattle なら、捕まえたか一度フィールドに戻った後のコマンドは、すぐにぶつかった別のポケモンとの戦闘なので、それも false。
        /// </summary>
        private bool WaitForCommand(TimeSpan timeout, CancellationToken cancellationToken, bool sameBattle = false)
        {
            bool ended = false;
            var field = new Stopwatch();
            long nextClose = 4000;
            for (var clock = Stopwatch.StartNew(); clock.Elapsed < timeout; Sleep(300, cancellationToken))
            {
                using Mat frame = CaptureBase(cancellationToken);
                if (BattleScreen.IsSelected(frame, FightCommand) && IsInBattle(cancellationToken))
                {
                    return !(sameBattle && ended);
                }

                // 逃げる途中でやめた時などは、ほかの行に合っている。
                if (BattleScreen.IsSelected(frame, RunCommandArea) || BattleScreen.IsSelected(frame, BagCommand))
                {
                    if (IsInBattle(cancellationToken))
                    {
                        Press(SwitchButton.DpadUp, 500, "「たたかう」に合わせる", cancellationToken, confirm: false);
                    }

                    continue;
                }

                // 捕まえた直後は、図鑑が出る前に少しだけフィールドの画面になる。続けて見えた時だけ、戻ったとみなす。
                if (!FieldScreen.IsBrightField(frame))
                {
                    field.Reset();
                }
                else if (field.ElapsedMilliseconds > 3000)
                {
                    return false;
                }
                else
                {
                    ended |= field.IsRunning;
                    field.Start();
                }

                // 捕まえた後の「手持ちに 加えました！」「ボックスへ 転送しました！」は、A を押すまで閉じない。
                if (!field.IsRunning && ReadText(frame, DialogArea) is var text &&
                    new[] { "加え", "ボックス", "転送", "手持ちに" }.Any(word => text.Contains(word, StringComparison.Ordinal)))
                {
                    ended = true;
                    Press(SwitchButton.A, 1500, "捕まえたポケモンの行き先を閉じる", cancellationToken, confirm: false);
                }
                else if (!sameBattle && !field.IsRunning && clock.ElapsedMilliseconds > nextClose)
                {
                    // 前の操作を途中でやめた時に開いたままのメニューや、相手を見る画面を閉じる。戦闘が始まった後は押さない。
                    nextClose = clock.ElapsedMilliseconds + 4000;
                    Press(SwitchButton.B, 1000, "開いている画面を閉じる", cancellationToken, confirm: false);
                }
            }

            throw new HatchStopException("戦闘の画面が思ったように進まないので、止めました。画面を確かめてください。");
        }

        private BattleState ReadBattle(CancellationToken cancellationToken)
        {
            for (int i = 0; i < 10; i++)
            {
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    if (BattleScreen.Read(frame) is { } state)
                    {
                        return state;
                    }
                }

                Sleep(300, cancellationToken);
            }

            throw new HatchStopException("相手のHPが読めないので、逃げずに止めました。画面を確かめてください。");
        }

        /// <summary>技の一覧は前に使った技に合っているので、名前を読んで合わせてから使う。</summary>
        private void UseMove(string move, CancellationToken cancellationToken)
        {
            Press(SwitchButton.A, 1200, "「たたかう」", cancellationToken, confirm: false);
            for (int attempt = 0; attempt < 8; attempt++)
            {
                int selected = -1, wanted = -1;
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    for (int row = 0; row < 4; row++)
                    {
                        int top = 397 + 74 * row;
                        if (BattleScreen.IsSelected(frame, new Rect(1140, top + 4, 100, 26)))
                        {
                            selected = row;
                        }

                        string key = PokemonNameMatcher.Loose(move);
                        string[] words = ReadText(frame, new Rect(976, top, 190, 38)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (words.Any(word => PokemonNameMatcher.Distance(PokemonNameMatcher.Loose(word), key) <= key.Length / 4))
                        {
                            wanted = row;
                        }
                    }
                }

                if (selected < 0 || wanted < 0)
                {
                    Sleep(500, cancellationToken);
                    continue;
                }

                if (selected == wanted)
                {
                    Press(SwitchButton.A, 2500, $"「{move}」を使う", cancellationToken, confirm: false);
                    return;
                }

                Press(selected < wanted ? SwitchButton.DpadDown : SwitchButton.DpadUp, 400, $"「{move}」に合わせる", cancellationToken, confirm: false);
            }

            throw new HatchStopException($"技の一覧で「{move}」を選べないので、逃げずに止めました。画面を確かめてください。");
        }

        /// <summary>バッグを開いて（最初は「かいふく」が出る）、先頭のポケモンに回復アイテムを使う。</summary>
        private void Heal(CancellationToken cancellationToken)
        {
            for (int move = 0; !IsRowSelected(BagCommand, cancellationToken); move++)
            {
                if (move >= 8)
                {
                    throw new HatchStopException("戦闘のコマンドで「バッグ」を選べないので、止めました。画面を確かめてください。");
                }

                Press(SwitchButton.DpadDown, 500, "「バッグ」に合わせる", cancellationToken, confirm: false);
            }

            Press(SwitchButton.A, 2500, "「バッグ」", cancellationToken, confirm: false);
            for (int row = 0; row < 14; row++)
            {
                string text;
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    text = ReadText(frame, ItemNameArea);
                }

                string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(PokemonNameMatcher.Loose).ToArray();
                if (HealItems.FirstOrDefault(item => words.Any(word => PokemonNameMatcher.Distance(word, PokemonNameMatcher.Loose(item)) <= 1)) is { } found)
                {
                    Press(SwitchButton.A, 1200, $"{found}を選ぶ", cancellationToken, confirm: false);
                    Press(SwitchButton.A, 1500, "「つかう」", cancellationToken, confirm: false);
                    if (!ReadDialog(cancellationToken).Contains("ポケモン", StringComparison.Ordinal))
                    {
                        break;
                    }

                    Press(SwitchButton.A, 4000, "先頭のポケモンに使う", cancellationToken, confirm: false);
                    _log($"{found}を使いました。");
                    return;
                }

                Press(SwitchButton.DpadDown, 500, $"回復アイテムを探す（今: {PokemonNameMatcher.Display(text)}）", cancellationToken, confirm: false);
            }

            throw new HatchStopException("回復アイテムを使えないので、逃げずに止めました。画面を確かめてください。");
        }

        private bool IsRowSelected(Rect row, CancellationToken cancellationToken)
        {
            using Mat frame = CaptureBase(cancellationToken);
            return BattleScreen.IsSelected(frame, row);
        }

        private void ThrowBall(string ball, CancellationToken cancellationToken)
        {
            Press(SwitchButton.X, 1500, "ボールを選ぶ", cancellationToken, confirm: false);
            for (int attempt = 0; attempt < 30; attempt++)
            {
                string text;
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    text = ReadText(frame, BallNameArea);
                }

                if (PokemonNameMatcher.Matches(text, ball))
                {
                    BallsThrown++;
                    Press(SwitchButton.A, 4000, $"{ball}を投げる", cancellationToken, confirm: false);
                    return;
                }

                Press(SwitchButton.DpadRight, 500, $"{ball}を探す（今: {PokemonNameMatcher.Display(text)}）", cancellationToken, confirm: false);
            }

            throw new HatchStopException($"{ball}が見つからないので、逃げずに止めました。画面を確かめてください。");
        }
    }
}
