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

        /// <summary>
        /// 親の言語（右上の名前の文字で見分ける）。Unknown は指定なし（国際孵化になるよう言語の違う 2 匹を優先する）。
        /// 例: 英語のタマゲタケ（Foongus）を使うなら Latin。
        /// </summary>
        public AutoGameApprication.Automation.Vision.NameLanguage Language { get; set; }

        /// <summary>親のボール（BallIcons の名前）。空なら指定なし。Discord から選び、別のポケモンを選ぶと消える。</summary>
        public string Ball { get; set; } = string.Empty;
    }

    /// <summary>孵化メニューの設定。プロジェクトファイルに保存する。</summary>
    public sealed class EggHatchSettings
    {
        public const int DefaultBoxCount = 32;

        public PokemonBoxSelection Parent1 { get; set; } = new();
        public PokemonBoxSelection Parent2 { get; set; } = new();

        /// <summary>孵化用のポケモン（特性ほのおのからだなど）と、それが入っているボックス。名前が空なら手持ちに加えない。</summary>
        public PokemonBoxSelection Hatcher { get; set; } = new();

        /// <summary>孵化させたいポケモンと、孵化したポケモンを入れるボックス。</summary>
        public PokemonBoxSelection Hatch { get; set; } = new();

        /// <summary>
        /// バスケットで受け取ったタマゴを入れるボックス（0 から）。-1 なら空のボックスを自動で探す。
        /// 空きが足りなければ次の空きのあるボックスへ進み、親・孵化用のポケモンのボックスには入れない。
        /// </summary>
        public int EggLandingBoxIndex { get; set; } = -1;

        /// <summary>
        /// 欲しい色違いの性別。Unknown（指定なし）なら、どの色違いでも止まる。
        /// 指定した時は、違う性別の色違いは残して知らせ、孵化を続ける。性別が読めない色違いは止めて知らせる。
        /// </summary>
        public Automation.Vision.PokemonGender ShinyGender { get; set; } = Automation.Vision.PokemonGender.Unknown;

        /// <summary>
        /// 色違い（欲しい性別のもの）が出ても止めずに、逃がさずに残して知らせ、手持ちとボックスに残っているタマゴを全部かえしてから終わる。
        /// 新しいタマゴは作りに行かない。オフなら色違いが出たところで止まる。
        /// </summary>
        public bool ContinueAfterShiny { get; set; }

        /// <summary>ボックス名の一覧。ゲーム内でボックス名を変えている場合に合わせて編集できる。</summary>
        public List<string> BoxNames { get; set; } = CreateDefaultBoxNames();

        public int DesiredCount { get; set; } = 1;

        /// <summary>自動孵化の動画を残す（準備・孵化のくり返しの最後の 1 回・色違いが出た回）。</summary>
        public bool RecordVideo { get; set; } = true;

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
            Hatcher ??= new PokemonBoxSelection();
            Hatcher.PokemonName ??= string.Empty;
            Steps ??= new HatchStepSettings();
            Steps.Normalize();

            // 前の版では孵化用のポケモンを Debug の工程の設定に持っていたので、こちらへ移す。
            if (string.IsNullOrWhiteSpace(Hatcher.PokemonName) && !string.IsNullOrWhiteSpace(Steps.HatcherName))
            {
                Hatcher.PokemonName = Steps.HatcherName.Trim();
                Hatcher.BoxIndex = Steps.HatcherBox > 0 ? Steps.HatcherBox - 1 : -1;
            }

            Steps.HatcherName = string.Empty;
            Steps.HatcherBox = 0;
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
