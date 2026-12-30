using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    // 色違いでなかった孵化ポケモンを逃がす（元に戻せないので、確かめられたものだけ）。
    public sealed partial class HatchStepRunner
    {
        /// <summary>この実行でタマゴを入れたと確かめた手持ちの欄（0 から）。手持ちが動いたら空にする。</summary>
        private readonly HashSet<int> _eggSlots = new();

        /// <summary>この実行で逃がした数。</summary>
        public int ReleasedTotal { get; private set; }

        /// <summary>タマゴを手持ちへ入れ終わった時に、タマゴがいる手持ちの欄を名前で確かめて覚える。</summary>
        private void RecordEggSlots(CancellationToken cancellationToken)
        {
            _eggSlots.Clear();
            if (!S.ReleaseHatched)
            {
                return;
            }

            for (int slot = S.EggFirstPartySlot - 1; slot < BoxScreenVision.PartyCount; slot++)
            {
                (string nickname, string species) = ReadSelectedName(BoxPosition.PartySlot(slot), cancellationToken);
                if (IsName(nickname, species, EggName))
                {
                    _eggSlots.Add(slot);
                }
            }

            _log($"タマゴを入れた手持ちの欄: {(_eggSlots.Count == 0 ? "なし" : string.Join("・", _eggSlots.OrderBy(x => x).Select(x => $"手持ち{x + 1}")))}（ここで孵ったポケモンだけを逃がす候補にします）。");
        }

        /// <summary>
        /// 色違いが居なかった後に、逃がしてよいと確かめられた孵化ポケモンを手持ちから逃がす。残ったポケモンの欄（詰めた後の番号）を返す。
        /// 少しでも迷ったら逃がさずに残す。逃がす操作の画面が思った通りでなければ、何も選ばずに止める。
        /// </summary>
        private List<int> ReleaseHatchedInParty(List<int> hatched, Dictionary<int, double> scores, int newlyHatched, Rect shinyArea, CancellationToken cancellationToken)
        {
            if (_ocr is not { IsAvailable: true })
            {
                _log("文字認識が使えないので、逃がしません。");
                return hatched;
            }

            if (_originalParty is { Count: > 0 } && !Tracking)
            {
                _log("孵化前の手持ちの場所を追いかけられていないので、取り違えないよう逃がしません。");
                return hatched;
            }

            var candidates = new List<int>();
            foreach (int slot in hatched)
            {
                string why =
                    !_eggSlots.Contains(slot) ? "この実行でタマゴを入れた欄と確かめられない" :
                    Tracking && _originalLocations.ContainsKey(PartyKey(slot)) ? "孵化前の手持ち" :
                    !scores.TryGetValue(slot, out double score) ? "色違いマークを測れていない" :
                    score >= S.ShinyMarkThreshold * S.ReleaseMaxShinyRatio ? $"色違いマークの値 {score:F3} がしきい値に近い" :
                    string.Empty;
                if (why.Length > 0)
                {
                    _log($"手持ち{slot + 1}は逃がしません（{why}）。");
                    continue;
                }

                candidates.Add(slot);
            }

            if (candidates.Count == 0)
            {
                return hatched;
            }

            if (candidates.Count > newlyHatched)
            {
                _log($"逃がす候補が {candidates.Count} 匹ですが、孵ったのが確かめられたのは {newlyHatched} 匹なので、取り違えないよう今回は逃がしません。");
                return hatched;
            }

            // 手持ちは抜けると下が上に詰まるので、下の欄から逃がす。
            var released = new List<int>();
            foreach (int slot in candidates.OrderByDescending(x => x))
            {
                if (ReleasePartySlot(slot, shinyArea, cancellationToken))
                {
                    released.Add(slot);
                }
            }

            ReleasedTotal += released.Count;
            _log($"孵ったポケモンを {released.Count} 匹逃がしました（この実行で {ReleasedTotal} 匹）。");
            return hatched.Where(slot => !released.Contains(slot))
                .Select(slot => slot - released.Count(r => r < slot))
                .ToList();
        }

        /// <summary>手持ちの slot のポケモンを逃がす。直前にもう一度名前と色違いマークを確かめる。逃がせたら true。</summary>
        private bool ReleasePartySlot(int slot, Rect shinyArea, CancellationToken cancellationToken)
        {
            BoxPosition position = BoxPosition.PartySlot(slot);
            MoveCursor(position, cancellationToken);
            Sleep(S.CursorWaitMilliseconds, cancellationToken);
            string name;
            using (Mat frame = CaptureBase(cancellationToken))
            {
                (string nickname, string species) = ReadNames(frame);
                double score = BoxScreenVision.ShinyMarkScore(frame, shinyArea);
                if (!BoxScreenVision.IsOccupied(frame, position) || !HasName(nickname, species) || IsName(nickname, species, EggName) ||
                    (!string.IsNullOrWhiteSpace(S.HatcherName) && IsName(nickname, species, S.HatcherName)) ||
                    score >= S.ShinyMarkThreshold * S.ReleaseMaxShinyRatio)
                {
                    _log($"手持ち{slot + 1}を確かめ直したら、逃がしてよいと言えなかったので残します（{PokemonNameMatcher.Display(nickname)}、色違いマーク {score:F3}）。");
                    return false;
                }

                name = PokemonNameMatcher.Display(string.IsNullOrWhiteSpace(nickname) ? species : nickname);
            }

            int partyBefore;
            using (Mat frame = CaptureBase(cancellationToken))
            {
                partyBefore = CountParty(frame);
            }

            MoveSnapshot? snapshot = TakeMoveSnapshot(position, cancellationToken);

            // 1. A で「（名前）を どうしますか?」のメニュー（移動する／強さを見る／もちものを持たせる／マーキング／逃がす／やめる）。
            Press(SwitchButton.A, S.ButtonWaitMilliseconds, $"手持ち{slot + 1}（{name}）のメニューを開く", cancellationToken);
            (bool menuShown, string menu) = WaitForText(text => Plain(text).Contains("とうしますか", StringComparison.Ordinal), cancellationToken);
            if (!menuShown)
            {
                CancelRelease(cancellationToken);
                throw new HatchStopException($"手持ち{slot + 1}で A を押しても「どうしますか?」のメニューが出ませんでした（読めた文字: {(menu.Length == 0 ? "なし" : menu)}）。何も逃がさずに止めました。");
            }

            // 2. 黄色のカーソルの文字が「逃がす」になるまで下を押す（並びが変わっても回数に頼らない）。
            if (!MoveHighlightTo(IsReleaseItem, "「逃がす」", MenuColumns, Math.Max(6, S.ReleaseMenuDownPresses + 2), SwitchButton.DpadDown, cancellationToken))
            {
                CancelRelease(cancellationToken);
                throw new HatchStopException("メニューで「逃がす」にカーソルを合わせられませんでした。何も逃がさずに止めました。");
            }

            Press(SwitchButton.A, S.ButtonWaitMilliseconds, "「逃がす」を選ぶ", cancellationToken);
            (bool promptShown, string prompt) = WaitForText(text => IsReleaseItem(text) && Plain(text).Contains("ますか", StringComparison.Ordinal), cancellationToken);
            if (!promptShown)
            {
                CancelRelease(cancellationToken);
                throw new HatchStopException($"「逃がす」を選んだのに「本当に 逃がしますか?」が出ませんでした（読めた文字: {(prompt.Length == 0 ? "なし" : prompt)}）。何も逃がさずに止めました。");
            }

            _log($"  会話: {prompt}");

            // 3. 最初は「いいえ」にあるので、黄色のカーソルが「はい」になるまで上を押す。
            if (!MoveHighlightTo(IsYes, "「はい」", ConfirmColumns, Math.Max(2, S.ReleaseConfirmUpPresses + 1), SwitchButton.DpadUp, cancellationToken, IsNo))
            {
                CancelRelease(cancellationToken);
                throw new HatchStopException("「本当に 逃がしますか?」で「はい」にカーソルを合わせられませんでした。何も逃がさずに止めました。");
            }

            Press(SwitchButton.A, S.ButtonWaitMilliseconds + 500, "「はい」で逃がす", cancellationToken);
            // 「（名前）を 逃がしてあげた / ばいばい（名前）」。読めなくても、下で手持ちが 1 匹減ったかを確かめる。
            (bool afterShown, string after) = WaitForText(IsReleasedText, cancellationToken);
            _log($"  会話: {(after.Length == 0 ? "（なし）" : after)}{(afterShown ? "" : "（逃がした文は読めませんでした）")}");
            // 下の案内（Y いれかえ など）も会話の欄に入るので、「文字が消えるまで A」にはしない。
            // A を押すのは逃がした後の文が読めている時だけにして、詰まってきた次のポケモンの上で A を押さないようにする。
            FinishReleaseDialog(cancellationToken);
            Sleep(S.CursorWaitMilliseconds, cancellationToken);

            // 4. 手持ちが 1 匹減ったかで確かめる。下の子が詰まってくる動きの途中を数えないよう、少しの間は数え直す。
            int partyAfter = WaitForPartyCount(partyBefore - 1, cancellationToken);
            if (partyAfter != partyBefore - 1)
            {
                partyAfter = RecountPartyAwayFrom(slot, partyBefore - 1, cancellationToken);
            }

            if (partyAfter != partyBefore - 1)
            {
                throw new HatchStopException($"手持ち{slot + 1}の{name}を逃がしたか確かめられません（手持ちの数 {partyBefore} → {partyAfter}、読めた文字: {(after.Length == 0 ? "なし" : after)}）。ボックスを確認してください。");
            }

            _log($"手持ち{slot + 1}の{name}を逃がしました（手持ち {partyBefore} → {partyAfter} 匹）。");
            if (snapshot is MoveSnapshot taken)
            {
                ShiftPartyUp(slot, taken.PartyCount);
            }

            ShiftKeptShinyUp(slot);

            return true;
        }

        /// <summary>「（名前）を 逃がしてあげた」「ばいばい（名前）」の文か。</summary>
        private static bool IsReleasedText(string text)
        {
            string plain = Plain(text);
            return plain.Contains("逃かして", StringComparison.Ordinal) || plain.Contains("にかして", StringComparison.Ordinal) ||
                   plain.Contains("はいはい", StringComparison.Ordinal) || plain.Contains("あけた", StringComparison.Ordinal);
        }

        /// <summary>逃がした後の文が読める間だけ A で送る。文が消えたら（下の案内だけになったら）押さずに戻る。</summary>
        private void FinishReleaseDialog(CancellationToken cancellationToken)
        {
            for (int i = 0; i < 4; i++)
            {
                string text = ReadDialog(cancellationToken);
                if (!IsReleasedText(text))
                {
                    return;
                }

                Press(SwitchButton.A, 800, $"逃がした後の会話を送る（{PokemonNameMatcher.Display(text)}）", cancellationToken);
            }

            _log("逃がした後の会話が消えません。これ以上 A は押さずに進みます。");
        }

        /// <summary>
        /// 逃がした後の数が合わない時に、カーソルを手持ち1（孵化役で、逃がさない欄）へ動かしてから数え直す。
        /// 空いた欄に残ったカーソルの印を、ポケモンと数えてしまうことがあるため。逃がした後の文がまだ出ている間は動かさない。
        /// 次に逃がす子へは ReleasePartySlot の最初で、画面のカーソルを探してから動かすので、ここで戻す必要はない。
        /// </summary>
        private int RecountPartyAwayFrom(int slot, int wanted, CancellationToken cancellationToken)
        {
            BoxPosition away = BoxPosition.PartySlot(slot == 0 ? 1 : 0);
            string text = ReadDialog(cancellationToken);
            if (IsReleasedText(text))
            {
                _log("逃がした後の会話がまだ出ているので、カーソルは動かさずに数え直しをやめます。");
                using Mat frame = CaptureBase(cancellationToken);
                return CountParty(frame);
            }

            _log($"手持ちの数が合わないので、カーソルを{away}へ動かして数え直します。");
            MoveCursor(away, cancellationToken);
            Sleep(S.CursorWaitMilliseconds, cancellationToken);
            int count = WaitForPartyCount(wanted, cancellationToken);
            _log($"  数え直した手持ちの数: {count} 匹");
            return count;
        }

        /// <summary>手持ちの数が wanted になるまで、2 秒ほど数え直す。ならなければ最後に数えた値を返す。</summary>
        private int WaitForPartyCount(int wanted, CancellationToken cancellationToken)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                int count;
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    count = CountParty(frame);
                }

                if (count == wanted || clock.ElapsedMilliseconds >= 2000)
                {
                    return count;
                }

                Sleep(250, cancellationToken);
            }
        }

        /// <summary>
        /// 比べるための形にする（濁点・半濁点を外し、空白を詰める）。文字認識は「ど」を「と」、「が」を「か」、「ば」を「は」と読むことがある。
        /// </summary>
        private static string Plain(string text)
        {
            var builder = new System.Text.StringBuilder();
            foreach (char c in text.Normalize(System.Text.NormalizationForm.FormKC).Normalize(System.Text.NormalizationForm.FormD))
            {
                if (c is '\u3099' or '\u309A' or '\u309B' or '\u309C' || char.IsWhiteSpace(c))
                {
                    continue;
                }

                builder.Append(c);
            }

            return builder.ToString().Normalize(System.Text.NormalizationForm.FormC);
        }

        /// <summary>
        /// 会話の文が wanted に合うまで、ボタンを押さずに読み直す（文が出きる前に読むと違う文字になるため）。
        /// 時間内に合わなければ、最後に読めた文と false を返す。
        /// </summary>
        private (bool Matched, string Text) WaitForText(Func<string, bool> wanted, CancellationToken cancellationToken, int timeoutMilliseconds = 3000)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            string text = string.Empty;
            while (true)
            {
                text = ReadDialog(cancellationToken);
                if (wanted(text))
                {
                    return (true, text);
                }

                if (clock.ElapsedMilliseconds >= timeoutMilliseconds)
                {
                    return (false, text);
                }

                Sleep(250, cancellationToken);
            }
        }

        private static bool IsReleaseItem(string text)
        {
            string plain = Plain(text);
            return plain.Contains("逃か", StringComparison.Ordinal) || plain.Contains("にかす", StringComparison.Ordinal) || plain.Contains("にかし", StringComparison.Ordinal);
        }

        /// <summary>「はい」の帯か（「いいえ」や「はいはい」（ばいばい）は違う）。</summary>
        private static bool IsYes(string text)
        {
            string plain = Plain(text);
            return plain == "はい" || (plain.Contains("はい", StringComparison.Ordinal) && !plain.Contains("いいえ", StringComparison.Ordinal) &&
                                       !plain.Contains("はいはい", StringComparison.Ordinal) && plain.Length <= 4);
        }

        /// <summary>「いいえ」の帯か。</summary>
        private static bool IsNo(string text)
        {
            string plain = Plain(text);
            return plain.Contains("いいえ", StringComparison.Ordinal) || plain == "いえ" || plain.EndsWith("いえ", StringComparison.Ordinal);
        }

        /// <summary>手持ちのメニュー（移動する…逃がす・やめる）の帯を探す横の範囲（1280x720 基準）。左の手持ちの欄の黄色を含めない。</summary>
        private static readonly (int Left, int Right) MenuColumns = (268, 560);

        /// <summary>「はい／いいえ」の帯を探す横の範囲。左の「もちもの」の黄色い文字を含めない。</summary>
        private static readonly (int Left, int Right) ConfirmColumns = (940, 1190);

        /// <summary>逃がすのをやめてボックスへ戻る（B 1 回で確認もメニューも閉じる。念のためもう 1 回押す前に確かめる）。</summary>
        private void CancelRelease(CancellationToken cancellationToken)
        {
            Press(SwitchButton.B, S.ButtonWaitMilliseconds, "逃がすのをやめる", cancellationToken);
            if (ReadDialog(cancellationToken).Length > 0)
            {
                Press(SwitchButton.B, S.ButtonWaitMilliseconds, "メニューを閉じる", cancellationToken);
            }
        }

        /// <summary>
        /// 黄色の帯（選ばれている行）の文字が wanted になるまで button を押す。押す前と後で、帯を何度か読み直して確かめる。
        /// - wanted と読めた帯が 2 回続けて同じ位置にあれば合格（古い画面や読みちがいで A を押さないため）。
        /// - 押すのは、帯が 2 回続けて同じ位置にあり、2 回とも wanted でない（other があれば 2 回とも other に当てはまる）時だけ。文字の完全一致は見ない。
        ///   読めない・読むたびに変わる時は、押さずに読み直す。
        /// - 押した後は、帯の位置が押す前から変わるのを待ってから読む（1.5 秒たっても変わらなければ、押せていなかったとみなす）。
        /// - 読めた文字は毎回ログに出す。3 秒読み直しても決められなければ、何もせずに false を返す。
        /// </summary>
        private bool MoveHighlightTo(Func<string, bool> wanted, string label, (int Left, int Right) columns, int maxPresses, SwitchButton button, CancellationToken cancellationToken,
            Func<string, bool>? other = null)
        {
            const int settleMilliseconds = 3000;
            const int moveMilliseconds = 1500;
            var waiting = System.Diagnostics.Stopwatch.StartNew();
            var sincePress = new System.Diagnostics.Stopwatch();
            int pressed = 0;
            int? pressedAtY = null;
            (int Y, string Text, bool Wanted)? previous = null;
            string lastSeen = "なし";
            while (true)
            {
                Sleep(150, cancellationToken);
                (int Y, string Text)? band;
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    List<(int Y, string Text)> reads = HighlightBands(frame, columns)
                        .Select(rect => (rect.Y, Text: ReadText(frame, rect)))
                        .Where(read => read.Text.Length > 0)
                        .ToList();
                    int index = reads.FindIndex(read => wanted(read.Text));
                    band = reads.Count == 0 ? null : reads[Math.Max(0, index)];
                }

                string seen = band is { } b ? $"{b.Text}（y {b.Y}）" : "なし";
                if (seen != lastSeen)
                {
                    _log($"    黄色のカーソルの文字: {seen}");
                    lastSeen = seen;
                }

                // 押した後、帯がまだ押す前の位置にある間は、古い画面かもしれないので決めない。
                if (pressedAtY is int before && band is { } moved && Math.Abs(moved.Y - before) <= 4 && sincePress.ElapsedMilliseconds < moveMilliseconds)
                {
                    previous = null;
                    continue;
                }

                if (band is not { } now)
                {
                    previous = null;
                    if (waiting.ElapsedMilliseconds >= settleMilliseconds)
                    {
                        _log($"  {label}が見つかりません（黄色のカーソルの文字が読めません）。");
                        return false;
                    }

                    continue;
                }

                bool isWanted = wanted(now.Text);
                // 文字の完全一致は見ない。帯の左のアイコンが「第」「0」「ー」などと読まれ、読むたびに変わるため（実機 0:25 のログ）。
                // 同じ位置で 2 回続けて、どちらも wanted か、どちらも wanted でない（other があれば両方とも other）なら決める。
                bool same = previous is { } last && Math.Abs(last.Y - now.Y) <= 4 && last.Wanted == isWanted &&
                            (isWanted || other is null || (other(last.Text) && other(now.Text)));
                previous = (now.Y, now.Text, isWanted);
                if (!same)
                {
                    if (waiting.ElapsedMilliseconds >= settleMilliseconds)
                    {
                        _log($"  {label}にあるか決められません（黄色のカーソルの文字: {now.Text}）。");
                        return false;
                    }

                    continue;
                }

                if (isWanted)
                {
                    _log($"  カーソルが{label}にあります（{now.Text}）。");
                    return true;
                }

                if (other is not null && !other(now.Text))
                {
                    // 「いいえ」とはっきり読めない時は押さない（押すと「はい」から外れることがある）。
                    if (waiting.ElapsedMilliseconds >= settleMilliseconds)
                    {
                        _log($"  {label}にあるか決められません（黄色のカーソルの文字: {now.Text}）。");
                        return false;
                    }

                    continue;
                }

                if (pressed >= maxPresses)
                {
                    _log($"  {label}が見つかりません（黄色のカーソルの文字: {now.Text}）。");
                    return false;
                }

                pressed++;
                pressedAtY = now.Y;
                previous = null;
                Press(button, S.CursorWaitMilliseconds, $"{label}へ（{pressed}）", cancellationToken);
                sincePress.Restart();
                waiting.Restart();
            }
        }

        /// <summary>
        /// 画面の中の、横に長い黄色の帯（選ばれている行）を探す。マスのカーソル（幅 80 くらい）や右上の名前の欄は除く。
        /// </summary>
        private static List<Rect> HighlightBands(Mat baseBgr, (int Left, int Right) columns)
        {
            using var hsv = new Mat();
            using var yellow = new Mat();
            Cv2.CvtColor(baseBgr, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(18, 120, 150), new Scalar(38, 255, 255), yellow);
            const int top = 80;
            const int minWidth = 150;
            const int maxGap = 30;
            var bands = new List<Rect>();
            int bandStart = -1, left = int.MaxValue, right = -1, emptyRows = 0;
            for (int y = top; y <= yellow.Rows; y++)
            {
                // 行の中の黄色の続き（文字で途切れても 30 px までの切れ目はつなぐ）のうち、一番長いもの。
                (int runLeft, int runRight) = (-1, -1);
                if (y < yellow.Rows)
                {
                    int start = -1, last = -1;
                    int from = Math.Clamp(columns.Left, 0, yellow.Cols);
                    int to = Math.Clamp(columns.Right, from, yellow.Cols);
                    for (int x = from; x <= to; x++)
                    {
                        bool on = x < to && yellow.At<byte>(y, x) > 0;
                        if (on)
                        {
                            start = start < 0 ? x : start;
                            last = x;
                        }
                        else if (start >= 0 && (x - last > maxGap || x == to))
                        {
                            if (last + 1 - start >= minWidth && last + 1 - start > runRight - runLeft)
                            {
                                (runLeft, runRight) = (start, last + 1);
                            }

                            start = -1;
                        }
                    }
                }

                if (runLeft >= 0)
                {
                    bandStart = bandStart < 0 ? y : bandStart;
                    left = Math.Min(left, runLeft);
                    right = Math.Max(right, runRight);
                    emptyRows = 0;
                }
                else if (bandStart >= 0 && (++emptyRows > 4 || y == yellow.Rows))
                {
                    // 文字の行で数行途切れても、同じ帯とみなす。
                    int height = y - emptyRows + 1 - bandStart;
                    if (height is >= 15 and <= 60)
                    {
                        bands.Add(new Rect(left, bandStart, right - left, height));
                    }

                    (bandStart, left, right, emptyRows) = (-1, int.MaxValue, -1, 0);
                }
            }

            return bands;
        }

        /// <summary>手持ちの欄が上から何匹埋まっているか。</summary>
        private static int CountParty(Mat baseBgr)
        {
            int count = 0;
            while (count < BoxScreenVision.PartyCount && BoxScreenVision.IsOccupied(baseBgr, BoxPosition.PartySlot(count)))
            {
                count++;
            }

            return count;
        }
    }
}
