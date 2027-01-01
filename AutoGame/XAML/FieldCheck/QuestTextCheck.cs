using System.Text.Json;
using AutoGameApprication.BlueberryQuests;
using AutoGameApprication.Navigation;
using OpenCvSharp;
using static AutoGameApprication.BlueberryQuests.QuestKind;

namespace FieldCheck;

/// <summary>課題の文の読み分けを確かめる。先頭の 3 つは本物の画面の文（2027/1/1）。ほかは想定のもの（読み違いも混ぜてある）。</summary>
internal static class QuestTextCheck
{
    private static readonly (string Text, QuestKind Kind, string? Type, QuestArea Area, QuestState State, int? Count)[] Cases =
    [
        ("テラスタルして 野生のポケモンを 倒そう！", TerastallizeAndDefeat, null, QuestArea.None, QuestState.None, null),
        ("おまかせバトルで 10匹 倒そう！", AutoBattle, null, QuestArea.None, QuestState.None, 10),
        ("あまかせバトルで10匹倒そう/", AutoBattle, null, QuestArea.None, QuestState.None, 10),
        ("わざマシンを 作ろう！", MakeMachine, null, QuestArea.None, QuestState.None, null),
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
        ("具材を 3つ以上 使った サンドイッチを 作ろう！", Sandwich, null, QuestArea.None, QuestState.None, 3),
        ("ポケモンの タマゴを かえそう！", HatchEgg, null, QuestArea.None, QuestState.None, null),
        ("友達と いっしょに サバンナエリアで 写真を 撮ろう！", Group, null, QuestArea.Savanna, QuestState.None, null),
        ("読めない 文字", Unknown, null, QuestArea.None, QuestState.None, null),
        ("", Unknown, null, QuestArea.None, QuestState.None, null)
    ];

    public static int Run(string database, string? screen)
    {
        if (screen is not null)
        {
            using Mat frame = Cv2.ImDecode(File.ReadAllBytes(screen), ImreadModes.Color);
            IReadOnlyList<Quest>? quests = QuestScreen.Read(frame, WindowsOcrLabelReader.Shared);
            Console.WriteLine(quests is null ? "課題の一覧ではありません。" : string.Join(Environment.NewLine, quests));
        }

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
        return wrong + CheckTypes(database) == 0 ? 0 : 1;
    }

    /// <summary>図鑑の全部にタイプがあり、課題で使う名前と同じで、知っているポケモンのタイプと合うか。</summary>
    private static int CheckTypes(string database)
    {
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(database));
        Dictionary<string, string[]> types = json.RootElement.GetProperty("pokemon").EnumerateArray().ToDictionary(
            item => item.GetProperty("name").GetString()!,
            item => item.GetProperty("types").EnumerateArray().Select(type => type.GetString()!).ToArray());
        int wrong = types.Count(item => item.Value.Length is not (1 or 2));
        foreach (string type in types.Values.SelectMany(value => value).Distinct())
        {
            wrong += QuestText.Parse($"{type}タイプの ポケモンを 1匹 捕まえよう！").Type == type ? 0 : 1;
        }

        (string Name, string Types)[] known =
        [
            ("ヘイラッシャ", "みず"), ("ギャラドス", "みず/ひこう"), ("ストライク", "むし/ひこう"), ("カラミンゴ", "ひこう/かくとう"),
            ("トロピウス", "くさ/ひこう"), ("ミガルーサ", "みず/エスパー"), ("シャリタツ", "ドラゴン/みず"), ("マリル", "みず/フェアリー"),
            ("クレベース", "こおり"), ("ピカチュウ", "でんき"), ("ゲンガー", "ゴースト/どく"), ("ハガネール", "はがね/じめん"),
            ("ウルガモス", "むし/ほのお"), ("バンギラス", "いわ/あく"), ("カビゴン", "ノーマル")
        ];
        foreach ((string name, string expected) in known)
        {
            if (string.Join("/", types[name]) != expected)
            {
                wrong++;
                Console.WriteLine($"ちがう: {name} → {string.Join("/", types[name])}");
            }
        }

        Quest water = QuestText.Parse("みずタイプの ポケモンを 1匹 捕まえよう！");
        wrong += water.AcceptsTypes(types["ギャラドス"]) && !water.AcceptsTypes(types["ストライク"]) ? 0 : 1;
        Console.WriteLine($"図鑑 {types.Count} 種のタイプを確かめました。まちがい {wrong}。");
        return wrong;
    }
}
