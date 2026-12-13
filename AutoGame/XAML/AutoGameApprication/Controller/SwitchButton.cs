namespace AutoGameApprication.Controller
{
    /// <summary>
    /// Switch コントローラーの物理ボタン。
    /// ゲームタイトル毎のコントローラー設定（GameTitles/*.json）の "button" にこの名前を書く。
    /// </summary>
    public enum SwitchButton
    {
        A,
        B,
        X,
        Y,
        L,
        R,
        ZL,
        ZR,
        Plus,
        Minus,
        Home,
        Capture,
        LeftStickClick,
        RightStickClick,
        DpadUp,
        DpadDown,
        DpadLeft,
        DpadRight,

        /// <summary>左スティックの傾き（移動など）。ボタンビットは持たない。</summary>
        LeftStick,

        /// <summary>右スティックの傾き（カメラ操作など）。ボタンビットは持たない。</summary>
        RightStick
    }

    /// <summary>
    /// SwitchButton をコントローラーへ送るレポートの値に変換する。
    /// ビット配置は Pico 側ファームウェアの SwitchDescriptors.h（SWITCH_MASK_*）と同じ。
    /// </summary>
    public static class SwitchButtonExtensions
    {
        public const byte HatNone = 0x08;

        /// <summary>ボタンのビットマスク。十字キーとスティックの傾きは 0。</summary>
        public static ushort ToMask(this SwitchButton button) => button switch
        {
            SwitchButton.Y => 1 << 0,
            SwitchButton.B => 1 << 1,
            SwitchButton.A => 1 << 2,
            SwitchButton.X => 1 << 3,
            SwitchButton.L => 1 << 4,
            SwitchButton.R => 1 << 5,
            SwitchButton.ZL => 1 << 6,
            SwitchButton.ZR => 1 << 7,
            SwitchButton.Minus => 1 << 8,
            SwitchButton.Plus => 1 << 9,
            SwitchButton.LeftStickClick => 1 << 10,
            SwitchButton.RightStickClick => 1 << 11,
            SwitchButton.Home => 1 << 12,
            SwitchButton.Capture => 1 << 13,
            _ => 0
        };

        /// <summary>十字キーの HAT 値。十字キー以外は HatNone。</summary>
        public static byte ToHat(this SwitchButton button) => button switch
        {
            SwitchButton.DpadUp => 0x00,
            SwitchButton.DpadRight => 0x02,
            SwitchButton.DpadDown => 0x04,
            SwitchButton.DpadLeft => 0x06,
            _ => HatNone
        };

        public static bool IsDpad(this SwitchButton button) => button.ToHat() != HatNone;

        public static bool IsStick(this SwitchButton button) =>
            button is SwitchButton.LeftStick or SwitchButton.RightStick;

        /// <summary>画面表示用の名前。</summary>
        public static string ToDisplayName(this SwitchButton button) => button switch
        {
            SwitchButton.Plus => "+",
            SwitchButton.Minus => "-",
            SwitchButton.Home => "HOME",
            SwitchButton.Capture => "キャプチャー",
            SwitchButton.LeftStickClick => "Lスティック押し込み",
            SwitchButton.RightStickClick => "Rスティック押し込み",
            SwitchButton.DpadUp => "十字キー上",
            SwitchButton.DpadDown => "十字キー下",
            SwitchButton.DpadLeft => "十字キー左",
            SwitchButton.DpadRight => "十字キー右",
            SwitchButton.LeftStick => "左スティック",
            SwitchButton.RightStick => "右スティック",
            _ => button.ToString()
        };
    }
}
