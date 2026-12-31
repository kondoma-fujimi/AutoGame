namespace AutoGameApprication.FieldSearch
{
    /// <summary>AUTO 画面の「フィールドの色違い探し」で選んだ内容。プロジェクトに保存する。</summary>
    public sealed class FieldSearchSettings
    {
        /// <summary>AUTO 画面に、卵孵化ではなくこちらを出すか。</summary>
        public bool Selected { get; set; }

        public string Target { get; set; } = string.Empty;

        /// <summary>見張る間の操作（一覧に出す名前）。空なら最初の項目。</summary>
        public string Operation { get; set; } = string.Empty;

        /// <summary>くり返す回数。0 なら見つかるまで続ける。</summary>
        public int Repeat { get; set; }

        public bool Sound { get; set; } = true;

        /// <summary>「湖の小島」などをくり返して見つけた時に、手持ちの先頭のポケモンで捕まえるか。false なら止まって知らせるだけ。</summary>
        public bool CatchShiny { get; set; } = true;

        public string Ball { get; set; } = "モンスターボール";

        /// <summary>手持ちの上から入れるポケモンの名前。空なら今の手持ちのまま。</summary>
        public List<string> Party { get; set; } = new();

        /// <summary>くり返している間の画面と操作を、これからの学習用に残すか。</summary>
        public bool KeepImages { get; set; } = true;
    }
}
