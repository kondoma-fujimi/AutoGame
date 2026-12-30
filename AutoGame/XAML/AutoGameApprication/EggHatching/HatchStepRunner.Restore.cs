using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    // 孵化を始める前の手持ちを覚えておき、終わったら同じ並びに戻す。
    // 同じ種類のポケモンが何匹もいるので、名前だけでなく「今どこにいるか」をポケモンを動かすたびに追いかける。
    // 追いかけられなくなったとき（開いているボックスが分からないなど）は、戻さずにログに出す。
    public sealed partial class HatchStepRunner
    {
        private sealed class OriginalMember
        {
            public OriginalMember(int slot, string nickname, string species)
            {
                Slot = slot;
                Nickname = nickname;
                Species = species;
            }

            public int Slot { get; }
            public string Nickname { get; }
            public string Species { get; }

            public string Display => PokemonNameMatcher.Display(string.IsNullOrWhiteSpace(Nickname) ? Species : Nickname);
        }

        /// <summary>孵化を始める前の手持ち（最初の回で覚える）。null はまだ覚えていない。</summary>
        private List<OriginalMember>? _originalParty;

        /// <summary>覚えた手持ちの今の場所（場所のキー → _originalParty の番号）。</summary>
        private readonly Dictionary<string, int> _originalLocations = new(StringComparer.Ordinal);

        /// <summary>追いかけられなくなった理由（空なら追いかけられている）。</summary>
        private string _trackingLost = string.Empty;

        /// <summary>今開いている（最後に開いた）ボックス。分からなければ -1。</summary>
        private int _viewBox = -1;

        private readonly record struct MoveSnapshot(bool TargetOccupied, int PartyCount);

        private void OnButtonSent(SwitchButton button)
        {
            if (_viewBox < 0)
            {
                return;
            }

            if (button == SwitchButton.R)
            {
                _viewBox = (_viewBox + 1) % BoxCount;
            }
            else if (button == SwitchButton.L)
            {
                _viewBox = (_viewBox - 1 + BoxCount) % BoxCount;
            }
        }

        private bool Tracking => _originalParty is not null && _trackingLost.Length == 0;

        private static string PartyKey(int slot) => $"P{slot}";

        private string? LocationKey(BoxPosition position) => position.Area switch
        {
            BoxArea.Party => PartyKey(position.Row),
            BoxArea.Box when _viewBox >= 0 => $"B{_viewBox}:{position.Row}:{position.Column}",
            _ => null
        };

        private static string DescribeKey(string key, Func<int, string> boxName)
        {
            if (key.StartsWith('P'))
            {
                return $"手持ち{int.Parse(key[1..]) + 1}";
            }

            string[] parts = key[1..].Split(':');
            return $"{boxName(int.Parse(parts[0]))}の{BoxPosition.Cell(int.Parse(parts[1]), int.Parse(parts[2]))}";
        }

        private void LoseTracking(string reason)
        {
            if (_trackingLost.Length == 0)
            {
                _trackingLost = reason;
                _log($"孵化前の手持ちの場所を追いかけられなくなりました（{reason}）。終わった時に手持ちは戻しません。");
            }
        }

        /// <summary>手持ちの名前が出ている欄の数を、名前の文字で数える（上から詰まっている）。</summary>
        private void RecordOriginalParty(CancellationToken cancellationToken)
        {
            if (_ocr is null)
            {
                _log("文字認識が使えないので、孵化前の手持ちは覚えません（終わった時に戻しません）。");
                _originalParty = new List<OriginalMember>();
                _trackingLost = "文字認識が使えない";
                return;
            }

            // 預けた先のマスを追いかけるため、今開いているボックスを名前で確かめておく（以後は L/R を押した回数で数える）。
            MoveCursorForBoxName(cancellationToken);
            using (Mat frame = CaptureBase(cancellationToken))
            {
                int index = ReadBoxName(frame).Index;
                if (index >= 0)
                {
                    _viewBox = index;
                }
            }

            var members = new List<OriginalMember>();
            for (int slot = 0; slot < BoxScreenVision.PartyCount; slot++)
            {
                (string nickname, string species) = ReadPartyName(slot, cancellationToken);
                if (!HasName(nickname, species))
                {
                    break;
                }

                members.Add(new OriginalMember(slot, nickname, species));
            }

            _originalParty = members;
            _originalLocations.Clear();
            for (int i = 0; i < members.Count; i++)
            {
                _originalLocations[PartyKey(members[i].Slot)] = i;
            }

            _log($"孵化を始める前の手持ちを覚えました（{string.Join("、", members.Select(member => $"{member.Slot + 1}:{member.Display}"))}）。終わったらこの並びに戻します。");
        }

        /// <summary>ポケモンを動かす前に、置く先にポケモンがいるかと手持ちの数を見ておく（覚えた手持ちを追いかけているときだけ）。</summary>
        private MoveSnapshot? TakeMoveSnapshot(BoxPosition to, CancellationToken cancellationToken)
        {
            if (!Tracking)
            {
                return null;
            }

            using Mat frame = CaptureBase(cancellationToken);
            int partyCount = 0;
            while (partyCount < BoxScreenVision.PartyCount && BoxScreenVision.IsOccupied(frame, BoxPosition.PartySlot(partyCount)))
            {
                partyCount++;
            }

            bool occupied = to.Area == BoxArea.Party ? to.Row < partyCount : BoxScreenVision.IsOccupied(frame, to);
            return new MoveSnapshot(occupied, partyCount);
        }

        /// <summary>
        /// ポケモンを動かした後、覚えた手持ちの場所を更新する。置く先にポケモンがいれば入れかわり、
        /// 手持ちから空きへ動かしたときは下の手持ちが 1 つずつ上に詰まる。空の手持ちへ置いたときは手持ちの一番下に入る。
        /// </summary>
        private void TrackMove(BoxPosition from, BoxPosition to, MoveSnapshot? snapshot, bool sent)
        {
            if (!Tracking || snapshot is not MoveSnapshot taken)
            {
                return;
            }

            if (!sent)
            {
                LoseTracking("ボタンを送らなかった");
                return;
            }

            string? fromKey = LocationKey(from);
            string? toKey = LocationKey(to);
            if (fromKey is null || toKey is null)
            {
                LoseTracking("開いているボックスが分からない");
                return;
            }

            bool hasFrom = _originalLocations.Remove(fromKey, out int fromMember);
            bool hasTo = _originalLocations.Remove(toKey, out int toMember);
            if (taken.TargetOccupied)
            {
                // 入れかわる。
                if (hasFrom)
                {
                    _originalLocations[toKey] = fromMember;
                }

                if (hasTo)
                {
                    _originalLocations[fromKey] = toMember;
                }

                return;
            }

            if (hasTo)
            {
                LoseTracking($"{to}は空きのはずなのに覚えたポケモンがいることになっている");
                return;
            }

            if (from.Area == BoxArea.Party)
            {
                // 手持ちが抜けたので、下の手持ちが上に詰まる。
                ShiftPartyUp(from.Row, taken.PartyCount);
            }

            string destination = to.Area == BoxArea.Party
                ? PartyKey(Math.Max(0, (from.Area == BoxArea.Party ? taken.PartyCount - 1 : taken.PartyCount)))
                : toKey;
            if (to.Area == BoxArea.Party && to.Row != (from.Area == BoxArea.Party ? taken.PartyCount - 1 : taken.PartyCount))
            {
                _log($"空の{to}へ置いたので、手持ちの一番下に入ったとみなします。");
            }

            if (hasFrom)
            {
                _originalLocations[destination] = fromMember;
            }
        }

        private void ShiftPartyUp(int vacated, int partyCount)
        {
            for (int slot = vacated + 1; slot < Math.Max(partyCount, BoxScreenVision.PartyCount); slot++)
            {
                if (_originalLocations.Remove(PartyKey(slot), out int member))
                {
                    _originalLocations[PartyKey(slot - 1)] = member;
                }
            }
        }

        private string? LocationOf(int member) =>
            _originalLocations.FirstOrDefault(pair => pair.Value == member).Key;

        private bool MatchesMember(string nickname, string species, OriginalMember member) =>
            HasName(nickname, species) &&
            ((member.Nickname.Length > 0 && (PokemonNameMatcher.Matches(nickname, member.Nickname) || PokemonNameMatcher.Matches(species, member.Nickname))) ||
             (member.Species.Length > 0 && (PokemonNameMatcher.Matches(species, member.Species) || PokemonNameMatcher.Matches(nickname, member.Species))));

        /// <summary>覚えておいた手持ちを、同じ並びに戻す。取り違えそうなときは動かさずに止める。</summary>
        private void RestoreOriginalParty(CancellationToken cancellationToken)
        {
            List<OriginalMember> members = _originalParty ?? new List<OriginalMember>();
            if (members.Count == 0)
            {
                return;
            }

            if (_trackingLost.Length > 0)
            {
                _log($"孵化前の手持ちの場所を追いかけられなかったので（{_trackingLost}）、手持ちは戻しません。");
                return;
            }

            var missing = Enumerable.Range(0, members.Count).Where(member => LocationOf(member) is null).ToList();
            if (missing.Count > 0)
            {
                throw new HatchStepException($"孵化前の手持ちのうち「{string.Join("・", missing.Select(member => members[member].Display))}」の場所が分からないので、手持ちは戻さずに止めます。");
            }

            _log("孵化を始める前の手持ちに戻します。");
            OpenBox(cancellationToken);
            for (int target = 0; target < members.Count; target++)
            {
                OriginalMember member = members[target];
                string key = LocationOf(target)!;
                if (key == PartyKey(target))
                {
                    continue;
                }

                string where = DescribeKey(key, BoxName);
                BoxPosition position;
                if (key.StartsWith('P'))
                {
                    position = BoxPosition.PartySlot(int.Parse(key[1..]));
                }
                else
                {
                    string[] parts = key[1..].Split(':');
                    GoToBox(int.Parse(parts[0]), cancellationToken);
                    position = BoxPosition.Cell(int.Parse(parts[1]), int.Parse(parts[2]));
                }

                (string nickname, string species) = ReadSelectedName(position, cancellationToken);
                if (!MatchesMember(nickname, species, member))
                {
                    throw new HatchStepException(
                        $"{where}には孵化前の手持ち{member.Slot + 1}「{member.Display}」がいるはずですが、「{PokemonNameMatcher.Display(string.IsNullOrWhiteSpace(nickname) ? species : nickname)}」でした。取り違えないよう、ここで止めます。");
                }

                _log($"孵化前の手持ち{member.Slot + 1}「{member.Display}」を{where}から手持ち{target + 1}へ戻します。");
                MovePokemon(position, BoxPosition.PartySlot(target), cancellationToken);
                if (!Tracking)
                {
                    throw new HatchStepException($"手持ちを戻している途中で場所を追いかけられなくなったので止めます（{_trackingLost}）。");
                }
            }

            // 孵化前の手持ちより下にいるポケモン（孵化用のポケモン・孵ったポケモンなど）は預ける。
            var keep = new HashSet<int>(Enumerable.Range(0, members.Count));
            DepositPartyExcept(keep, cancellationToken, avoidReserved: true);

            for (int target = 0; target < members.Count; target++)
            {
                (string nickname, string species) = ReadPartyName(target, cancellationToken);
                if (!MatchesMember(nickname, species, members[target]))
                {
                    _log($"手持ち{target + 1}は「{PokemonNameMatcher.Display(string.IsNullOrWhiteSpace(nickname) ? species : nickname)}」で、孵化前の「{members[target].Display}」と違うようです。確かめてください。");
                }
            }

            _log($"孵化を始める前の手持ちに戻しました（{string.Join("、", members.Select(member => member.Display))}）。");
        }

        // ------------------------------------------------------------------
        // 右上の名前の読み違いを防ぐ
        // ------------------------------------------------------------------

        /// <summary>
        /// 右上の文字が名前らしいか。数字だけ・記号だけ・1 文字だけの読み取り結果（空の欄で「4」などと読むことがある）は名前とみなさない。
        /// </summary>
        private static bool HasName(string nickname, string species) => LooksLikeName(nickname) || LooksLikeName(species);

        private static bool LooksLikeName(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            int letters = text.Count(char.IsLetter);
            return letters >= 2;
        }

        /// <summary>
        /// 手持ちの欄の名前を読む。名前らしい文字が読めても欄の見た目が空なら、少し待って読み直し、2 回とも読めた時だけ名前とする。
        /// </summary>
        private (string Nickname, string Species) ReadPartyName(int slot, CancellationToken cancellationToken)
        {
            BoxPosition position = BoxPosition.PartySlot(slot);
            MoveCursor(position, cancellationToken);
            Sleep(S.CursorWaitMilliseconds, cancellationToken);
            string nickname, species;
            bool occupied;
            using (Mat frame = CaptureBase(cancellationToken))
            {
                (nickname, species) = ReadNames(frame);
                occupied = BoxScreenVision.IsOccupied(frame, position);
            }

            if (!HasName(nickname, species))
            {
                return (string.Empty, string.Empty);
            }

            if (occupied)
            {
                return (nickname, species);
            }

            // 欄は空に見えるのに文字が読めた。読み違いのことがあるので読み直す。
            Sleep(400, cancellationToken);
            using Mat again = CaptureBase(cancellationToken);
            (string nickname2, string species2) = ReadNames(again);
            if (HasName(nickname2, species2))
            {
                return (nickname2, species2);
            }

            _log($"手持ち{slot + 1}は空に見え、読み直すと名前が出なかったので空とみなします（1 回目に読めた文字: {PokemonNameMatcher.Display(nickname)}{PokemonNameMatcher.Display(species)}）。");
            return (string.Empty, string.Empty);
        }
    }
}
