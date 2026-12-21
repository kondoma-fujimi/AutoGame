namespace AutoGameApprication.EggHatching
{
    /// <summary>孵化メニューで選んだポケモンとボックス。</summary>
    public sealed class PokemonBoxSelection
    {
        /// <summary>全国図鑑No.（未選択は 0）。</summary>
        public int DexNo { get; set; }

        /// <summary>選んだときのポケモン名（表示・確認用）。</summary>
        public string PokemonName { get; set; } = string.Empty;

        /// <summary>ボックスの位置（0 始まり。ボックス1 = 0）。未選択は -1。</summary>
        public int BoxIndex { get; set; } = -1;

        /// <summary>選んだときのボックス名（表示・確認用）。</summary>
        public string BoxName { get; set; } = string.Empty;
    }

    /// <summary>孵化メニューの設定。プロジェクトファイルに保存する。</summary>
    public sealed class EggHatchSettings
    {
        public const int DefaultBoxCount = 32;

        public PokemonBoxSelection Parent1 { get; set; } = new();
        public PokemonBoxSelection Parent2 { get; set; } = new();

        /// <summary>孵化させたいポケモンと、孵化したポケモンを入れるボックス。</summary>
        public PokemonBoxSelection Hatch { get; set; } = new();

        /// <summary>ボックス名の一覧。ゲーム内でボックス名を変えている場合に合わせて編集できる。</summary>
        public List<string> BoxNames { get; set; } = CreateDefaultBoxNames();

        public int DesiredCount { get; set; } = 1;

        /// <summary>各工程の設定（Debug の「孵化ステップ実行」画面で入力する）。</summary>
        public HatchStepSettings Steps { get; set; } = new();

        public static List<string> CreateDefaultBoxNames()
        {
            return Enumerable.Range(1, DefaultBoxCount).Select(number => $"ボックス{number}").ToList();
        }

        /// <summary>古いプロジェクトファイルなどで欠けている項目を補う。</summary>
        public void Normalize()
        {
            Parent1 ??= new PokemonBoxSelection();
            Parent2 ??= new PokemonBoxSelection();
            Hatch ??= new PokemonBoxSelection();
            Steps ??= new HatchStepSettings();
            Steps.Normalize();
            if (BoxNames is null || BoxNames.Count == 0)
            {
                BoxNames = CreateDefaultBoxNames();
            }

            if (DesiredCount < 1)
            {
                DesiredCount = 1;
            }
        }
    }
}
