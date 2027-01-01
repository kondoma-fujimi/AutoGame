using AutoGameApprication.PokemonData;

namespace AutoGameApprication.EggHatching
{
    /// <summary>次に孵化させるポケモンと、その親にするポケモン（もう一方の親はメタモン）。</summary>
    public sealed record NextHatchTarget(PokemonEntry Hatch, PokemonEntry Parent)
    {
        public const string DittoName = "メタモン";

        /// <summary>タマゴから生まれない・親になれないポケモンのタマゴグループ。</summary>
        private const string NoEggGroup = "タマゴみはっけん";

        public string Describe => $"{Hatch.Name}（親: {Parent.Name} と {DittoName}）";

        /// <summary>入力された名前から作る。作れなければ null と、そのわけ（Discord にそのまま返せる文）。</summary>
        public static NextHatchTarget? Create(string? hatchText, string? parentText, IReadOnlyList<PokemonEntry> candidates, string gameTitle, out string error)
        {
            error = string.Empty;
            PokemonEntry? hatch = PokemonDatabase.Find(hatchText, candidates);
            if (hatch is null)
            {
                error = $"「{hatchText?.Trim()}」は{gameTitle}のポケモンに見つかりません。";
                return null;
            }

            bool parentGiven = !string.IsNullOrWhiteSpace(parentText);
            PokemonEntry? parent = parentGiven ? PokemonDatabase.Find(parentText, candidates) : hatch;
            if (parent is null)
            {
                error = $"親の「{parentText!.Trim()}」は{gameTitle}のポケモンに見つかりません。";
                return null;
            }

            if (parent.Name == DittoName)
            {
                error = $"{DittoName}は、もう一方の親に使います。{DittoName}ではない方の親を選んでください。";
                return null;
            }

            if (parent.EggGroups.Contains(NoEggGroup))
            {
                error = parentGiven
                    ? $"{parent.Name}は親になれないポケモンです。"
                    : $"{parent.Name}は自分では親になれないポケモンです。進化した後のポケモンがいれば「親」に選んでください（例: ピチューなら親はピカチュウ）。";
                return null;
            }

            return new NextHatchTarget(hatch, parent);
        }

        /// <summary>
        /// 孵化の設定を、このポケモンに書きかえる。メタモンの親はそのまま使い、もう一方の親だけを入れかえる。
        /// 入れかえた親はどのボックスにいるか分からないので、ボックスは指定なし（全部のボックスを名前で探す）にする。
        /// </summary>
        public void ApplyTo(EggHatchSettings egg)
        {
            egg.Normalize();
            bool parent1IsDitto = egg.Parent1.PokemonName == DittoName;
            bool parent2IsDitto = egg.Parent2.PokemonName == DittoName;
            bool replaceParent1 = !parent1IsDitto;
            if (Replace(replaceParent1 ? egg.Parent1 : egg.Parent2, Parent.DexNo, Parent.Name))
            {
                ClearIcon(egg, replaceParent1);
            }

            if (!parent1IsDitto && !parent2IsDitto)
            {
                Replace(egg.Parent2, PokemonDatabase.Find(DittoName, PokemonDatabase.All)?.DexNo ?? 132, DittoName);
                ClearIcon(egg, parent1: false);
            }

            // 孵ったポケモンを入れるボックスは、前のまま使う。
            egg.Hatch.DexNo = Hatch.DexNo;
            egg.Hatch.PokemonName = Hatch.Name;
        }

        private static bool Replace(PokemonBoxSelection selection, int dexNo, string name)
        {
            if (selection.PokemonName == name)
            {
                return false;
            }

            selection.DexNo = dexNo;
            selection.PokemonName = name;
            selection.BoxIndex = -1;
            selection.BoxName = string.Empty;
            selection.Language = Automation.Vision.NameLanguage.Unknown;
            return true;
        }

        private static void ClearIcon(EggHatchSettings egg, bool parent1)
        {
            if (parent1)
            {
                egg.Steps.Parent1IconPng = Array.Empty<byte>();
            }
            else
            {
                egg.Steps.Parent2IconPng = Array.Empty<byte>();
            }
        }
    }
}
