using AutoGameApprication.EggHatching;

namespace AutoGameApprication
{
    /// <summary>
    /// プロジェクトの設定。プロジェクトファイル（*.json）としてそのまま保存する。
    /// </summary>
    public sealed class GameSettings
    {
        /// <summary>プロジェクト名。既存プロジェクト一覧に表示する。</summary>
        public string ProjectName { get; set; } = string.Empty;

        /// <summary>ゲームタイトルの識別子（GameTitles/*.json の id）。コントローラー設定の読み込みに使う。</summary>
        public string GameTitleId { get; set; } = string.Empty;

        /// <summary>ゲームタイトルの表示名。</summary>
        public string GameTitle { get; set; } = "タイトル未設定";
        public string OutputDirectory { get; set; } = Environment.CurrentDirectory;
        public string ComPortName { get; set; } = "COM3";
        public int CaptureDeviceIndex { get; set; } = 0;

        // キャプチャボードのデバイス名。設定されていれば番号よりも優先して使う
        // （USBの抜き差しなどで番号が変わっても同じキャプチャボードを開けるようにするため）。
        public string CaptureDeviceName { get; set; } = string.Empty;

        /// <summary>スリープ防止。操作が 10 分なければ右スティックを少し倒して、Switch がスリープしないようにする。</summary>
        public bool KeepAwake { get; set; } = true;

        /// <summary>孵化メニュー（AUTO）で入力した内容。</summary>
        public EggHatchSettings EggHatch { get; set; } = new();

        /// <summary>AUTO 画面の「フィールドの色違い探し」で選んだ内容。</summary>
        public FieldSearch.FieldSearchSettings FieldSearch { get; set; } = new();

        /// <summary>キャラクター移動（マップの目的地・記録したルート）。</summary>
        public global::AutoGameApprication.Navigation.NavigationSettings Navigation { get; set; } = new();
    }
}
