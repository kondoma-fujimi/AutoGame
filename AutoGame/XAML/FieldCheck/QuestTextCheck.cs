using AutoGameApprication.BlueberryQuests;
using static AutoGameApprication.BlueberryQuests.QuestKind;

namespace FieldCheck;

/// <summary>課題の文の読み分けを確かめる。ゲームの画面はまだ撮れていないので、文は想定のもの（読み違いも混ぜてある）。</summary>
internal static class QuestTextCheck
{
    private static readonly (string Text, QuestKind Kind, string? Type, QuestArea Area, QuestState State, int? Count)[] Cases =
    [
        ("ポケモンを 1匹 捕まえよう！", Catch, null, QuestArea.None, QuestState.None, 1),
        ("みずタイプの ポケモンを 1匹 捕まえよう！", Catch, "みず", QuestArea.None, QuestState.None, 1),
        ("みすタイフの ホケモンを 1匹 捕まえよう", Catch, "みず", QuestArea.None, QuestState.None, 1),
        ("ゴーストタイプの 野生のポケモンを 撮影しよう！", Photo, "ゴースト", QuestArea.None, QuestState.None, null),
        ("？？タイプの ポケモンを 1匹 捕まえよう！", Unknown, null, QuestArea.None, QuestState.None, 1),
        ("サバンナエリアで 野生のポケモンを 撮影しよう！", Photo, null, QuestArea.Savanna, QuestState.None, null),
        ("ポーラエリアで 野生のポケモンを 撮影しよう！", Photo, null, QuestArea.Polar, QuestState.None, null),
        ("〇〇エリアで 野生のポケモンを 撮影しよう！", Unknown, null, QuestArea.None, QuestState.None, null),
        ("泳いでいる 野生のポケモンを 撮影しよう！", Photo, null, QuestArea.None, QuestState.Swimming, null),
        ("空を 飛んでいる 野生のポケモンを 撮影しよう！", Photo, null, QuestArea.None, QuestState.Flying, null),
        ("おまかせバトルで 野生のポケモンを 10匹 たおそう！", AutoBattle, null, QuestArea.None, QuestState.None, 10),
        ("野生のポケモンに 気づかれずに 勝負を しかけよう！", SneakUp, null, QuestArea.None, QuestState.None, null),
        ("テラスタルして 野生のポケモンを たおそう！", TerastallizeAndDefeat, null, QuestArea.None, QuestState.None, null),
        ("テラスタルした 野生のポケモンと 勝負しよう！", BattleWildTera, null, QuestArea.None, QuestState.None, null),
        ("テラレイドバトルで 勝利しよう！", TeraRaid, null, QuestArea.None, QuestState.None, null),
        ("落ちている 道具を 10回 拾おう！", PickUpItems, null, QuestArea.None, QuestState.None, 10),
        ("500m 移動しよう！", Travel, null, QuestArea.None, QuestState.None, 500),
        ("ポケモンを 洗って あげよう！", WashPokemon, null, QuestArea.None, QuestState.None, null),
        ("わざマシンを 作ろう！", MakeMachine, null, QuestArea.None, QuestState.None, null),
        ("具材を 3つ以上 使った サンドイッチを 作ろう！", Sandwich, null, QuestArea.None, QuestState.None, 3),
        ("ポケモンの タマゴを かえそう！", HatchEgg, null, QuestArea.None, QuestState.None, null),
        ("友達と いっしょに サバンナエリアで 写真を 撮ろう！", Group, null, QuestArea.Savanna, QuestState.None, null),
        ("読めない 文字", Unknown, null, QuestArea.None, QuestState.None, null),
        ("", Unknown, null, QuestArea.None, QuestState.None, null)
    ];

    public static int Run()
    {
        int wrong = 0;
        foreach (var item in Cases)
        {
            Quest quest = QuestText.Parse(item.Text);
            if ((quest.Kind, quest.Type, quest.Area, quest.State, quest.Count) != (item.Kind, item.Type, item.Area, item.State, item.Count))
            {
                wrong++;
                Console.WriteLine($"ちがう: 「{item.Text}」 → {quest}");
            }
        }

        Console.WriteLine($"{Cases.Length} 文のうち {Cases.Length - wrong} 文が正しく読み分けられました。");
        return wrong == 0 ? 0 : 1;
    }
}
