using AutoGameApprication.PokemonData;

namespace AutoGameApprication.EggHatching
{
    /// <summary>次に孵化させるポケモンと、その親にするポケモン（もう一方の親はメタモン）と、親のボール（空なら指定なし。タマゴのボールは、メタモンではない方の親と同じになる）。</summary>
    public sealed record NextHatchTarget(PokemonEntry Hatch, PokemonEntry Parent, string Ball = "", bool UseLp = false)
    {
        public const string DittoName = "メタモン";

        /// <summary>タマゴから生まれない・親になれないポケモンのタマゴグループ。</summary>
        private const string NoEggGroup = "タマゴみはっけん";

        public string Describe => $"{Hatch.Name}（親: {(Ball.Length == 0 ? "" : $"{Ball}の")}{Parent.Name} と {DittoName}）{DescribeLp(UseLp)}";

        public const string LpOn = "使う";
        public const string LpOff = "使わない";

        /// <summary>Discord で選んだ LP の使用。省いた時は「使わない」。</summary>
        public static bool ParseLp(string? text) => text?.Trim() == LpOn;

        public static string DescribeLp(bool use) => use ? "・お金が足りなければLPで払う" : "";

        /// <summary>入力された名前から作る。作れなければ null と、そのわけ（Discord にそのまま返せる文）。</summary>
        public static NextHatchTarget? Create(string? hatchText, string? parentText, string? ballText, string? lpText, IReadOnlyList<PokemonEntry> candidates, string gameTitle, out string error)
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

            string ball = string.Empty;
            if (!string.IsNullOrWhiteSpace(ballText))
            {
                if (BallIcons.Find(ballText) is not { } found)
                {
                    error = $"「{ballText.Trim()}」は、まだ画面で見分けられません。選べるボール: {string.Join("、", BallIcons.Names)}";
                    return null;
                }

                ball = found;
            }

            return new NextHatchTarget(hatch, parent, ball, ParseLp(lpText));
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

            PokemonBoxSelection replaced = replaceParent1 ? egg.Parent1 : egg.Parent2;
            if (Ball.Length > 0 && replaced.Ball != Ball)
            {
                // 前と違うボールの親は、別のボックスにいるかもしれない。
                replaced.BoxIndex = -1;
                replaced.BoxName = string.Empty;
            }

            replaced.Ball = Ball;

            if (!parent1IsDitto && !parent2IsDitto)
            {
                Replace(egg.Parent2, PokemonDatabase.Find(DittoName, PokemonDatabase.All)?.DexNo ?? 132, DittoName);
                ClearIcon(egg, parent1: false);
            }

            // メタモンの国は、相手の親に合わせて選ばせる（指定なしなら、国際孵化になる子をボックスから探す）。
            (replaceParent1 ? egg.Parent2 : egg.Parent1).Language = Automation.Vision.NameLanguage.Unknown;

            // 孵ったポケモンを入れるボックスは、前のまま使う。
            egg.Hatch.DexNo = Hatch.DexNo;
            egg.Hatch.PokemonName = Hatch.Name;
            egg.Steps.PayWithLpWhenShort = UseLp;
        }

        private static bool Replace(PokemonBoxSelection selection, int dexNo, string name)
        {
            if (selection.PokemonName == name)
            {
                return false;
            }

            selection.DexNo = dexNo;
            selection.PokemonName = name;
            selection.Ball = string.Empty;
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
