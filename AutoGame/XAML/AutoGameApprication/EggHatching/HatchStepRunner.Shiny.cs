using AutoGameApprication.Automation.Vision;

namespace AutoGameApprication.EggHatching
{
    // 逃がさずに残した色違い（欲しい性別でない、または「色違いが出ても残りのタマゴをかえす」）の場所を追いかける。
    public sealed partial class HatchStepRunner
    {
        /// <summary>手持ちにいる、残した色違い（手持ちの欄 → 名前）。</summary>
        private readonly Dictionary<int, string> _keptShiny = new();

        private readonly List<string> _keptShinyPlaces = new();

        /// <summary>残した色違いの数（この実行の間）。</summary>
        public int ShinyKept { get; private set; }

        /// <summary>残した色違いと、今わかっている場所（「ムックル: ボックス15の2段目3列目」など）。</summary>
        public IReadOnlyList<string> KeptShinyPlaces => _keptShinyPlaces;

        /// <summary>ボックスのタマゴが無くなったら、最初からやり直さずに終わる（残りのタマゴだけかえす時・色違いを残した後）。</summary>
        public bool FinishWhenEggsRunOut { get; set; }

        /// <summary>色違いを残した時に呼ぶ（動画の「色違い」を残すため）。工程を実行するスレッドから呼ばれる。</summary>
        public Action? ShinyKeptCallback { get; set; }

        private static string GenderName(PokemonGender gender) => gender switch
        {
            PokemonGender.Male => "オス",
            PokemonGender.Female => "メス",
            _ => "不明",
        };

        private void KeepShiny(int slot, string name, string message)
        {
            ShinyKept++;
            _keptShiny[slot] = name;
            _keptShinyPlaces.Add($"{name}: 手持ち{slot + 1}");
            _log(message);
            Warn($"{message}今は手持ち{slot + 1}にいます。場所が変わったらまた知らせます。", "shiny");
            try
            {
                ShinyKeptCallback?.Invoke();
            }
            catch (Exception exception)
            {
                _log($"色違いの動画を残せませんでした（{exception.Message}）。孵化は続けます。");
            }
        }

        /// <summary>残した色違いを手持ちから動かした後に、行き先を覚えて知らせる。</summary>
        private void OnKeptShinyMoved(string name, BoxPosition to)
        {
            string place = to.Area == BoxArea.Party
                ? $"手持ち{to.Row + 1}"
                : $"{(_viewBox >= 0 ? BoxName(_viewBox) : "ボックス（番号不明）")}の{to.Row + 1}段目{to.Column + 1}列目";
            if (to.Area == BoxArea.Party)
            {
                _keptShiny[to.Row] = name;
            }

            int index = _keptShinyPlaces.FindLastIndex(entry => entry.StartsWith(name + ": 手持ち", StringComparison.Ordinal));
            if (index >= 0)
            {
                _keptShinyPlaces[index] = $"{name}: {place}";
            }
            else
            {
                _keptShinyPlaces.Add($"{name}: {place}");
            }

            string message = $"残した色違い候補（{name}）を{place}へ移しました。";
            _log(message);
            Warn(message, "shiny-place");
        }

        /// <summary>手持ちの slot を逃がした後、下にいた残した色違いの欄を 1 つ上へずらす。</summary>
        private void ShiftKeptShinyUp(int slot)
        {
            foreach (int key in _keptShiny.Keys.Where(key => key > slot).OrderBy(key => key).ToList())
            {
                string name = _keptShiny[key];
                _keptShiny.Remove(key);
                _keptShiny[key - 1] = name;
            }
        }
    }
}
