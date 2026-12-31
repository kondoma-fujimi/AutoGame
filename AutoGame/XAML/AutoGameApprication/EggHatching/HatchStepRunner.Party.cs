using AutoGameApprication.Automation.Vision;

namespace AutoGameApprication.EggHatching
{
    /// <summary>フィールドで使う手持ちをそろえる。</summary>
    public sealed partial class HatchStepRunner
    {
        /// <summary>
        /// names の順に、手持ちの上からそろえる。手持ちにいなければ、全部のボックスを名前で探して移す。
        /// ほかの手持ちは、手持ちがいっぱいで入らない時だけ、入れかわりでボックスのそのマスへ入る。見つからなければ止める。
        /// </summary>
        public void ArrangeParty(IReadOnlyList<string> names, CancellationToken cancellationToken)
        {
            if (names.Count == 0)
            {
                return;
            }

            RequireOcr("手持ちを名前でそろえる");
            OpenBox(cancellationToken);
            var settled = new HashSet<int>();
            for (int slot = 0; slot < names.Count; slot++)
            {
                int at = FindInParty(names[slot], settled, cancellationToken);
                if (at < 0)
                {
                    at = BringFromBoxes(names[slot], slot, cancellationToken);
                }

                if (at != slot)
                {
                    _log($"「{names[slot]}」を手持ち{at + 1}から手持ち{slot + 1}へ移します。");
                    MovePokemon(BoxPosition.PartySlot(at), BoxPosition.PartySlot(slot), cancellationToken);
                }

                (string nickname, string species) = ReadSelectedName(BoxPosition.PartySlot(slot), cancellationToken);
                if (!IsName(nickname, species, names[slot]))
                {
                    throw new HatchStopException($"手持ち{slot + 1}に「{names[slot]}」を入れられませんでした。画面を確かめてください。");
                }

                settled.Add(slot);
            }

            _log($"手持ちをそろえました（{string.Join("、", names)}）。");
            CloseToField(cancellationToken);
        }

        /// <summary>全部のボックスを今の所から順に探し、見つけたら手持ちに移して、その位置を返す。</summary>
        private int BringFromBoxes(string name, int wantedSlot, CancellationToken cancellationToken)
        {
            _log($"「{name}」が手持ちにいないので、ボックスを順に探します。");
            for (int box = 0; box < BoxCount; box++)
            {
                if (box > 0)
                {
                    Press(Controller.SwitchButton.R, 700, "次のボックスへ", cancellationToken);
                }

                foreach (BoxPosition cell in OccupiedCells(cancellationToken))
                {
                    (string nickname, string species) = ReadSelectedName(cell, cancellationToken);
                    if (!IsName(nickname, species, name))
                    {
                        continue;
                    }

                    int slot = wantedSlot;
                    using (OpenCvSharp.Mat frame = CaptureBase(cancellationToken))
                    {
                        // 空きがあれば空きに入れて、ほかの手持ちを動かさない。
                        slot = Enumerable.Range(0, BoxScreenVision.PartyCount).FirstOrDefault(index => !BoxScreenVision.IsOccupied(frame, BoxPosition.PartySlot(index)), wantedSlot);
                    }

                    _log($"「{name}」をボックスの{cell}で見つけました。手持ち{slot + 1}へ移します。");
                    MovePokemon(cell, BoxPosition.PartySlot(slot), cancellationToken);
                    return slot;
                }
            }

            throw new HatchStopException($"手持ちに選んだ「{name}」が、手持ちにもボックスにも見つかりません。");
        }
    }
}
