using System.Diagnostics;
using AutoGameApprication.FieldSearch;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using AutoGameApprication.PokemonData;
using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    // フィールドの色違い探しから使う操作。メニュー・ピクニック・戦闘の扱いは孵化と同じものを使う。
    public sealed partial class HatchStepRunner
    {
        /// <summary>戦闘中に Y で開く「様子を見る」の画面で、相手の名前が出る場所。</summary>
        private static readonly Rect OpponentNameArea = new(545, 94, 165, 36);

        /// <summary>
        /// 探しているポケモンの名前。指定すると、戦闘になった時に相手の名前を確かめ、これと同じ時と読めない時は逃げずに止める。
        /// null なら確かめずに逃げる（孵化。色違いはタマゴから出るので、野生の相手は見ない）。
        /// </summary>
        public string? WantedPokemon { get; init; }

        /// <summary>戦闘の相手が色違いかを見分けたもの。WantedPokemon を指定した時だけ使う。</summary>
        public Func<Encounter>? OpponentLook { get; init; }

        /// <summary>探している間に別の色違いと戦闘になった時に投げるボール。null なら捕まえずに止める。</summary>
        public string? ShinyBall { get; init; }

        /// <summary>別の色違いと戦闘になった時に、捕まえる前に呼ぶ。</summary>
        public Action<string>? ShinyMet { get; init; }

        /// <summary>ピクニックを開いてすぐ終わる。まわりのポケモンが入れ替わる。</summary>
        public void RefreshFieldPokemon(CancellationToken cancellationToken)
        {
            try
            {
                StartPicnic(cancellationToken);
            }
            catch (HatchStepException) when (HasText(ReadDialog(cancellationToken), "ライド"))
            {
                LeaveRide(cancellationToken);
                StartPicnic(cancellationToken);
            }

            QuitPicnicQuickly(cancellationToken);
        }

        /// <summary>ピクニックを開こうとして、水の中から岸に上がる。もう陸にいれば、出た会話かピクニックを閉じるだけになる。</summary>
        public void ClimbOutOfWater(CancellationToken cancellationToken)
        {
            OpenMainMenu(cancellationToken);
            SelectCursorItem(GameScreen.MainMenu, S.MenuPicnicIndex, "メニュー", cancellationToken);
            Press(SwitchButton.A, S.ButtonWaitMilliseconds, "ピクニックを選ぶ", cancellationToken);
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 12000; Sleep(300, cancellationToken))
            {
                string dialog = ReadDialog(cancellationToken);
                if (HasText(dialog, "ライド"))
                {
                    LeaveRide(cancellationToken);
                    return;
                }

                if (HasText(dialog, "できない"))
                {
                    // 「せまくて ピクニックは できないようだ」など。陸にいる。
                    Press(SwitchButton.A, 1200, "会話を閉じる", cancellationToken);
                    return;
                }

                if (Analyze(cancellationToken).Screen == GameScreen.Picnic)
                {
                    QuitPicnicQuickly(cancellationToken);
                    return;
                }
            }

            throw new HatchStepException("水の中から岸に上がれたかが分かりません。");
        }

        /// <summary>
        /// 水に入るとライドポケモンに乗り、「ライドしているときに ピクニックは できない！」と出る。
        /// 水の中でこの会話を閉じると「あわてて 水の中から 上がった！」と出て、最後にいた岸に戻る。陸の上なら、＋で降りる。
        /// </summary>
        private void LeaveRide(CancellationToken cancellationToken)
        {
            Press(SwitchButton.A, 1500, "会話を閉じる", cancellationToken);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                // ふりがなの付いた漢字は読み落としやすいので、どれか 1 つ読めればよい。
                string dialog = ReadDialog(cancellationToken);
                if (new[] { "あわて", "わてて", "から", "上が", "がった" }.Any(word => dialog.Contains(word, StringComparison.Ordinal)))
                {
                    Press(SwitchButton.A, 4000, "岸に上がる", cancellationToken);
                    _log("水の中から岸に上がりました。");
                    return;
                }

                Sleep(500, cancellationToken);
            }

            Press(SwitchButton.Plus, 2500, "ライドポケモンから降りる", cancellationToken);
        }

        /// <summary>
        /// 始めたばかりのピクニックを終わる。何百回もくり返すので、決まった時間を待たずに、画面が変わりしだい進む。
        /// 始まった直後は画面の判定がゆれるので、開いているかは見直さない。
        /// </summary>
        private void QuitPicnicQuickly(CancellationToken cancellationToken)
        {
            // 始まって数秒はボタンが効かないので、確認が出るまで短い間隔で押す。
            var start = Stopwatch.StartNew();
            do
            {
                if (start.ElapsedMilliseconds > 8000)
                {
                    // しゃがんでいる時など。立ってから終わる。
                    QuitPicnic(cancellationToken);
                    return;
                }

                Press(S.PicnicQuitButton, 600, "ピクニックを終わる", cancellationToken);
            }
            while (!ReadDialog(cancellationToken).Contains("やめよう", StringComparison.Ordinal));

            Press(SwitchButton.A, 300, "「やめようか？」に はい", cancellationToken);
            int onField = 0;
            var answered = Stopwatch.StartNew();
            for (var clock = Stopwatch.StartNew(); onField < 2; Sleep(100, cancellationToken))
            {
                // 確認が出きる前の A は効かず、「やめようか？」が出たままになることがあるので、残っていればもう一度答える。
                if (answered.ElapsedMilliseconds > 1500)
                {
                    if (ReadDialog(cancellationToken).Contains("やめよう", StringComparison.Ordinal))
                    {
                        Press(SwitchButton.A, 300, "「やめようか？」が残っているので、もう一度 はい", cancellationToken);
                    }

                    answered.Restart();
                }

                using Mat frame = CaptureBase(cancellationToken);
                onField = FieldScreen.Prepare(frame) ? onField + 1 : 0;
                if (clock.ElapsedMilliseconds > 10000)
                {
                    throw new HatchStepException("ピクニックを終わった後、フィールドの画面に戻りません。");
                }
            }

            _log("ピクニックを終わりました。");
        }

        /// <summary>戦闘中か（何も押さない）。</summary>
        public bool IsBattle(CancellationToken cancellationToken) => _ocr is not null && IsInBattle(cancellationToken);

        /// <summary>戦闘中なら逃げて true を返す。逃げてはいけない相手なら HatchStopException で止める。</summary>
        public bool HandleBattle(CancellationToken cancellationToken) => EscapeIfInBattle(cancellationToken);

        /// <summary>
        /// 戦闘から逃げ、フィールドが見えたらすぐに戻る。立ち止まっていると、近くのポケモンにまた襲われるため。
        /// 色違いかどうかは見ないので、呼ぶ前に確かめておく。
        /// </summary>
        public void EscapeQuickly(CancellationToken cancellationToken) => EscapeBattle(cancellationToken, quick: true);

        private bool WaitBrightField(int milliseconds, CancellationToken cancellationToken)
        {
            int seen = 0;
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < milliseconds; Sleep(60, cancellationToken))
            {
                using Mat frame = CaptureBase(cancellationToken);
                seen = FieldScreen.IsBrightField(frame) ? seen + 1 : 0;
                if (seen >= 2)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// フィールドの画面が消えている間、戦闘が始まるのかを待ち、戦闘なら HandleBattle と同じにして true。
        /// 戦闘の始まりの演出の間は、コマンドがまだ出ていないため。フィールドが見えているか、時間内に始まらなければ false。
        /// </summary>
        public bool HandleStartingBattle(CancellationToken cancellationToken)
        {
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 12000; Sleep(300, cancellationToken))
            {
                if (EscapeIfInBattle(cancellationToken))
                {
                    return true;
                }

                if (WaitBrightField(300, cancellationToken))
                {
                    return false;
                }
            }

            return false;
        }

        /// <summary>ほかの画面（右から出る通知など）が開いたままなら、閉じてフィールドへ戻す。開いたままだと X が効かない。</summary>
        public void CloseLeftoverScreen(CancellationToken cancellationToken)
        {
            if (!WaitBrightField(1000, cancellationToken))
            {
                ReturnToField(cancellationToken);
            }
        }

        /// <summary>途中で止まった時に、開いている画面を閉じてフィールドへ戻す。</summary>
        public void ReturnToField(CancellationToken cancellationToken)
        {
            RecoverToField(cancellationToken);
            QuitPicnicIfOpen(cancellationToken);
        }

        /// <summary>
        /// ゲームのレポートを書いて、フィールドに戻る。書けたら true。
        /// 近くのポケモンを待たせているので、うまくいかない時は止まらず、書かないまま閉じて false。
        /// </summary>
        public bool WriteReport(CancellationToken cancellationToken)
        {
            // 戦闘中の X はボールを選ぶ画面になり、レポートは書けない。
            if (IsInBattle(cancellationToken))
            {
                return false;
            }

            bool written = false;
            Press(SwitchButton.X, S.ButtonWaitMilliseconds, "メニューを開く", cancellationToken);
            if (TryWaitScreen(screen => screen == GameScreen.MainMenu, TimeSpan.FromSeconds(4), cancellationToken))
            {
                Press(SwitchButton.R, 600, "「レポート」を選ぶ", cancellationToken);
                if (WaitDialog("レポート", TimeSpan.FromSeconds(4), cancellationToken))
                {
                    Press(SwitchButton.A, 600, "レポートを書く", cancellationToken);
                    // 「しっかり 書き残した！」。小さい「っ」は「つ」と読むことがある。
                    written = WaitDialog("かり", TimeSpan.FromSeconds(6), cancellationToken);
                    // 書いている途中で会話を閉じようとしないように、書き終わりの文が出そろうのを待つ。
                    Sleep(1000, cancellationToken);
                }
            }

            for (int i = 0; i < 6; i++)
            {
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    if (FieldScreen.IsBrightField(frame))
                    {
                        break;
                    }
                }

                Press(SwitchButton.B, 800, "レポートとメニューを閉じる", cancellationToken, confirm: false);
            }

            return written;
        }

        /// <summary>読んだ文字に word があるか。「レポート」が「レホート」と読まれることがあるので、濁点・半濁点と小さい文字の違いは無視する。</summary>
        private static bool HasText(string text, string word) => HomeScreen.Key(text).Contains(HomeScreen.Key(word), StringComparison.Ordinal);

        private bool WaitDialog(string word, TimeSpan timeout, CancellationToken cancellationToken)
        {
            for (var clock = Stopwatch.StartNew(); clock.Elapsed < timeout; Sleep(200, cancellationToken))
            {
                if (HasText(ReadDialog(cancellationToken), word))
                {
                    return true;
                }
            }

            _log($"会話に「{word}」が見つかりませんでした: {ReadDialog(cancellationToken)}");
            return false;
        }

        /// <summary>逃げてよい相手か確かめる。探しているポケモンか、名前が読めなければ止める。</summary>
        private void StopIfWanted(string wanted, CancellationToken cancellationToken)
        {
            if (IsOpponent(wanted, cancellationToken))
            {
                throw new HatchStopException($"{wanted}と戦闘になったので、逃げずに止めました。色違いか、画面を確かめてください。");
            }
        }

        /// <summary>
        /// 相手が色違いなら、種類によらず逃げない。捕まえて（ShinyBall が null なら捕まえずに）ShinyOpponentException で止める。
        /// 始まりの演出を見逃して分からない時も、逃げずに止める。
        /// </summary>
        private void StopIfShiny(string wanted, CancellationToken cancellationToken)
        {
            Encounter? look = OpponentLook?.Invoke();
            if (look is not { LooksShiny: true })
            {
                StopIfUnseen(look);
                return;
            }

            string name = ReadOpponentName(wanted, cancellationToken) ?? "ポケモン";
            if (ShinyBall is not { } ball)
            {
                throw new ShinyOpponentException($"色違いらしい{name}と戦闘になったので、逃げずに止めました。画面を確かめてください。");
            }

            throw new ShinyOpponentException(CatchShinyOpponent(name, ball, cancellationToken));
        }

        private static void StopIfUnseen(Encounter? look)
        {
            if (look is { SawIntro: false })
            {
                throw new HatchStopException("戦闘の始まりを見ていなかったので、相手が色違いか分かりません。逃げずに止めました。画面を確かめてください。");
            }
        }

        /// <summary>色違いの相手を捕まえて、結果の文を返す。</summary>
        private string CatchShinyOpponent(string name, string ball, CancellationToken cancellationToken)
        {
            string met = $"色違いらしい{name}と戦闘になりました！";
            _log(met + "逃げずに捕まえます。");
            ShinyMet?.Invoke(met + "これから捕まえます。");
            try
            {
                return Capture(name, ball, cancellationToken)
                    ? $"{met}{name}を捕まえました。色違いか、確かめてください。レポートはまだ書いていません。"
                    : $"{met}捕まえる前に戦闘が終わりました。画面を確かめてください。";
            }
            catch (HatchStepException exception)
            {
                throw new ShinyOpponentException($"{met}捕まえる途中で止まりました。{exception.Message}");
            }
        }

        /// <summary>戦闘の相手の名前。読めなければ null。</summary>
        private string? ReadOpponentName(string wanted, CancellationToken cancellationToken)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                string text = ReadOpponentText(cancellationToken);
                if (PokemonNameMatcher.Matches(text, wanted))
                {
                    return wanted;
                }

                if (FindOtherSpecies(text, wanted, PokemonDatabase.ForGame(_settings.GameTitleId).Select(entry => entry.Name)) is { } species)
                {
                    return species;
                }

                _log($"戦闘の相手の名前が読めません（読めた文字: {PokemonNameMatcher.Display(text)}）。");
            }

            return null;
        }

        /// <summary>「様子を見る」を開いて、相手の名前の所の文字を読む。</summary>
        private string ReadOpponentText(CancellationToken cancellationToken)
        {
            Press(SwitchButton.Y, 1200, "相手の名前を見る", cancellationToken, confirm: false);
            string text;
            using (Mat frame = CaptureBase(cancellationToken))
            {
                // 「ヤドン」のような短い名前は文字認識が見落とすことがあるので、横に 2 つ並べて長くしてから読む。
                using var name = new Mat(frame, OpponentNameArea);
                using var twice = new Mat();
                Cv2.HConcat(new[] { name, name }, twice);
                text = ReadText(twice, new Rect(0, 0, twice.Width, twice.Height));
            }

            Press(SwitchButton.B, 1200, "戦闘のコマンドへ戻る", cancellationToken, confirm: false);
            return text;
        }

        /// <summary>戦闘の相手が wanted か。名前が読めなければ止める。</summary>
        private bool IsOpponent(string wanted, CancellationToken cancellationToken)
        {
            string name = ReadOpponentName(wanted, cancellationToken)
                ?? throw new HatchStopException("戦闘になりましたが、相手の名前が読めないので、逃げずに止めました。画面を確かめてください。");
            if (name == wanted)
            {
                return true;
            }

            _log($"戦闘の相手は{name}です。{wanted}ではありません。");
            return false;
        }

        /// <summary>
        /// 読んだ文字に当たるポケモン。文字認識の 1 文字違い（ストライク → ストライワ など）は、4 文字以上の名前なら許す。
        /// 決まらない時と、探しているポケモンの名前にも似ている時は null。
        /// </summary>
        internal static string? FindOtherSpecies(string text, string wanted, IEnumerable<string> names)
        {
            // 同じ画像を何通りかで読んだ結果が空白で並ぶので、1 つずつ比べる。
            string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(PokemonNameMatcher.Loose).ToArray();
            string target = PokemonNameMatcher.Loose(wanted);
            if (words.Any(word => PokemonNameMatcher.Distance(word, target) <= target.Length / 2))
            {
                return null;
            }

            return names
                .Select(name => (Name: name, Key: PokemonNameMatcher.Loose(name)))
                .Select(entry => (entry.Name, entry.Key, Distance: words.Select(word => PokemonNameMatcher.Distance(word, entry.Key)).DefaultIfEmpty(int.MaxValue).Min()))
                .Where(entry => entry.Distance == 0 || (entry.Distance == 1 && entry.Key.Length >= 4))
                .OrderBy(entry => entry.Distance)
                .Select(entry => entry.Name)
                .FirstOrDefault();
        }
    }
}
