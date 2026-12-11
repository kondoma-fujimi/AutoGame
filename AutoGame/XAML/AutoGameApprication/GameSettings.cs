namespace AutoGameApprication
{
    public sealed class GameSettings
    {
        public string GameTitle { get; set; } = "タイトル未設定";
        public string OutputDirectory { get; set; } = Environment.CurrentDirectory;
        public string ComPortName { get; set; } = "COM3";
        public int CaptureDeviceIndex { get; set; } = 0;

        // キャプチャボードのデバイス名。設定されていれば番号よりも優先して使う
        // （USBの抜き差しなどで番号が変わっても同じキャプチャボードを開けるようにするため）。
        public string CaptureDeviceName { get; set; } = string.Empty;
    }
}
