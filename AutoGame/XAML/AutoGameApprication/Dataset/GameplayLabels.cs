namespace AutoGameApprication.Dataset
{
    /// <summary>
    /// 記録に付ける「何の作業をしているか」のラベル。
    /// Id は学習用のファイル（frames.csv など）に書く英数字の名前。後から変えると過去の記録と合わなくなるので変えないこと。
    /// </summary>
    public sealed record GameplayLabel(string Id, string DisplayName, string Description)
    {
        public override string ToString() => DisplayName;
    }

    public static class GameplayLabels
    {
        public static IReadOnlyList<GameplayLabel> All { get; } = new[]
        {
            new GameplayLabel("field_explore", "フィールド移動・ポケモン探し", "フィールドを歩いて目当てのポケモンを探す"),
            new GameplayLabel("field_encounter", "フィールドでポケモンに接触", "見つけたポケモンに近づいてぶつかる（戦闘開始まで）"),
            new GameplayLabel("battle", "ポケモンと対戦", "戦闘中の技選択・交代など"),
            new GameplayLabel("catch", "ポケモンを捕まえる", "ボール選択・投げる・捕獲後の画面"),
            new GameplayLabel("picnic_egg", "ピクニック（卵の受け取り）", "ピクニックの開始・バスケットから卵を受け取る・片付け"),
            new GameplayLabel("box", "ボックス操作", "ボックスを開く・ポケモンの移動・整理"),
            new GameplayLabel("fly_to_restaurant", "そらをとぶ後にレストランへ移動", "そらをとぶで着いた場所からレストランまで歩く"),
            new GameplayLabel("fly", "そらをとぶ（地図操作）", "地図を開いて目的地を選ぶ"),
            new GameplayLabel("hatch", "孵化", "自転車で走って卵を孵す"),
            new GameplayLabel("menu", "メニュー操作", "Xメニュー・バッグ・レポートなど"),
            new GameplayLabel("other", "その他", "上のどれにも当てはまらない操作"),
        };

        public static GameplayLabel Default => All[0];

        public static GameplayLabel? Find(string? id) =>
            All.FirstOrDefault(label => string.Equals(label.Id, id, StringComparison.OrdinalIgnoreCase));
    }
}
