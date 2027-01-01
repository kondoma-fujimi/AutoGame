using System.Text;

namespace AutoGameApprication.BlueberryQuests
{
    public enum QuestKind
    {
        /// <summary>文字から決められない。自動では進めない。</summary>
        Unknown,
        /// <summary>みんなでする課題（ユニオンサークル）。1 人では進められない。</summary>
        Group,
        Catch,
        Photo,
        AutoBattle,
        SneakUp,
        TerastallizeAndDefeat,
        BattleWildTera,
        TeraRaid,
        PickUpItems,
        Travel,
        WashPokemon,
        MakeMachine,
        Sandwich,
        HatchEgg
    }

    public enum QuestArea { None, Savanna, Coastal, Canyon, Polar }

    public enum QuestState { None, Flying, Swimming }

    /// <summary>課題 1 つ。Type は「みず」など。指定が無ければ null。Count は読めなければ null。</summary>
    public sealed record Quest(QuestKind Kind, string? Type, QuestArea Area, QuestState State, int? Count, string Text)
    {
        /// <summary>ポケモンの種類（タイプ）を見分けないと進められない課題か。</summary>
        public bool NeedsSpecies => Kind is QuestKind.Catch or QuestKind.Photo && Type is not null;

        /// <summary>このタイプのポケモンで、タイプの指定を満たすか。指定が無ければ、どのポケモンでもよい。</summary>
        public bool AcceptsTypes(IEnumerable<string> types) => Type is null || types.Contains(Type);
    }

    /// <summary>
    /// ブルーレクリエーションの課題の文を読み分ける。文字認識は濁点やふりがなで読み違えるので、濁点を無視して、決め手の言葉だけを見る。
    /// 決め手がそろわない時は Unknown にして、思いこみで進めない。
    /// </summary>
    public static class QuestText
    {
        private static readonly string[] Types =
        [
            "ノーマル", "ほのお", "みず", "でんき", "くさ", "こおり", "かくとう", "どく", "じめん",
            "ひこう", "エスパー", "むし", "いわ", "ゴースト", "ドラゴン", "あく", "はがね", "フェアリー"
        ];

        private static readonly (string Word, QuestArea Area)[] Areas =
        [
            ("サバンナ", QuestArea.Savanna), ("コースト", QuestArea.Coastal), ("キャニオン", QuestArea.Canyon), ("ポーラ", QuestArea.Polar)
        ];

        public static Quest Parse(string recognized)
        {
            string key = Key(recognized);
            bool Has(params string[] words) => words.Any(word => key.Contains(Key(word), StringComparison.Ordinal));

            // 「タイプ」の前にタイプ名がある時だけ取る。タイプの課題なのに名前が読めなければ、ほかのポケモンで済ませてしまわないよう Unknown。
            string? type = Types.FirstOrDefault(name => key.Contains(Key(name + "タイプ"), StringComparison.Ordinal));
            bool unreadType = type is null && Has("タイプ");
            // 濁点を無視すると「ゴースト」と「コースト」が同じになるので、「エリア」まで見る。
            QuestArea area = Areas.FirstOrDefault(item => Has(item.Word + "エリア")).Area;
            bool unreadArea = area == QuestArea.None && Has("エリア");
            QuestState state = Has("飛んで", "とんで") ? QuestState.Flying : Has("泳いで", "およいで") ? QuestState.Swimming : QuestState.None;

            QuestKind kind =
                Has("友達", "ともだち", "みんなで", "ヒント", "ブロック") ? QuestKind.Group :
                unreadType || unreadArea ? QuestKind.Unknown :
                Has("サンドイッチ") ? QuestKind.Sandwich :
                Has("わざマシン") ? QuestKind.MakeMachine :
                Has("レイド") ? QuestKind.TeraRaid :
                Has("まかせバトル") ? QuestKind.AutoBattle :
                Has("撮影", "写真", "撮ろう") ? QuestKind.Photo :
                Has("タマゴ") ? QuestKind.HatchEgg :
                Has("洗") ? QuestKind.WashPokemon :
                Has("気づかれ", "背後", "不意") ? QuestKind.SneakUp :
                Has("テラスタル") && Has("野生") ? TeraKind(Has) :
                Has("捕まえ", "つかまえ") ? QuestKind.Catch :
                Has("拾", "ひろ") ? QuestKind.PickUpItems :
                Has("移動", "進もう") ? QuestKind.Travel :
                QuestKind.Unknown;
            return new Quest(kind, type, area, state, Number(key), recognized.Trim());
        }

        /// <summary>「テラスタルして 野生を倒す」と「テラスタルした野生と戦う」は逆のことなので、つなぎの言葉が読めた時だけ分ける。</summary>
        private static QuestKind TeraKind(Func<string[], bool> has) =>
            has(["テラスタルして", "テラスタルさせ"]) ? QuestKind.TerastallizeAndDefeat :
            has(["テラスタルした", "テラスタルの"]) ? QuestKind.BattleWildTera :
            QuestKind.Unknown;

        /// <summary>空白と濁点・半濁点を除き、カタカナをひらがなにそろえる。</summary>
        private static string Key(string text)
        {
            var key = new StringBuilder(text.Length);
            foreach (char c in text.Normalize(NormalizationForm.FormKC).Normalize(NormalizationForm.FormD))
            {
                if (char.IsWhiteSpace(c) || c is '\u3099' or '\u309A' or '\u309B' or '\u309C')
                {
                    continue;
                }

                key.Append(c is >= '\u30A1' and <= '\u30F6' ? (char)(c - 0x60) : c);
            }

            return key.ToString();
        }

        private static int? Number(string key)
        {
            string digits = new(key.SkipWhile(c => !char.IsAsciiDigit(c)).TakeWhile(char.IsAsciiDigit).ToArray());
            return int.TryParse(digits, out int value) ? value : null;
        }
    }
}
