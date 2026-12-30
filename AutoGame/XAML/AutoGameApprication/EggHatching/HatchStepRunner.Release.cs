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

            MoveSnapshot? snapshot = TakeMoveSnapshot(position, cancellationToken);
            Press(SwitchButton.A, S.ButtonWaitMilliseconds, $"手持ち{slot + 1}（{name}）のメニューを開く", cancellationToken);
            for (int i = 0; i < S.ReleaseMenuDownPresses; i++)
            {
                Press(SwitchButton.DpadDown, S.CursorWaitMilliseconds, $"「にがす」へ（{i + 1}/{S.ReleaseMenuDownPresses}）", cancellationToken);
            }

            Press(SwitchButton.A, S.ButtonWaitMilliseconds, "「にがす」を選ぶ", cancellationToken);
            string prompt = ReadDialog(cancellationToken);
            if (!prompt.Contains("にがし", StringComparison.Ordinal) && !prompt.Contains("逃が", StringComparison.Ordinal))
            {
                // 違う項目を選んだ。逃がさずに戻して止める。
                for (int i = 0; i < 4; i++)
                {
                    Press(SwitchButton.B, S.ButtonWaitMilliseconds, "メニューを閉じる", cancellationToken);
                }

                throw new HatchStopException($"メニューで「にがす」を選んだつもりが「にがしますか」が出ませんでした（読めた文字: {(prompt.Length == 0 ? "なし" : prompt)}）。何も逃がさずに止めました。「メニューで『にがす』まで下を押す回数」を確認してください。");
            }

            _log($"  会話: {prompt}");
            for (int i = 0; i < S.ReleaseConfirmUpPresses; i++)
            {
                Press(SwitchButton.DpadUp, S.CursorWaitMilliseconds, "「はい」へ", cancellationToken);
            }

            Press(SwitchButton.A, S.ButtonWaitMilliseconds + 500, "「はい」で逃がす", cancellationToken);
            string after = ReadDialog(cancellationToken);
            bool done = after.Contains("にがした", StringComparison.Ordinal) || after.Contains("バイバイ", StringComparison.Ordinal) ||
                        after.Contains("逃がした", StringComparison.Ordinal);
            if (!done)
            {
                FinishDialog(cancellationToken);
                using Mat check = CaptureBase(cancellationToken);
                (string nickname, string species) = ReadNames(check);
                if (HasName(nickname, species) && PokemonNameMatcher.Display(nickname) == name)
                {
                    throw new HatchStopException($"「にがしますか」の後に逃がした文が出ず、手持ち{slot + 1}に{name}が残っています（「いいえ」を選んだようです）。「『はい』まで上を押す回数」を確認してください。");
                }

                throw new HatchStopException($"手持ち{slot + 1}の{name}を逃がしたかどうか確かめられません（読めた文字: {(after.Length == 0 ? "なし" : after)}）。ボックスを確認してください。");
            }

            _log($"  会話: {after}");
            FinishDialog(cancellationToken);
            _log($"手持ち{slot + 1}の{name}を逃がしました。");
            if (snapshot is MoveSnapshot taken)
            {
                ShiftPartyUp(slot, taken.PartyCount);
            }

            return true;
        }
    }
}
