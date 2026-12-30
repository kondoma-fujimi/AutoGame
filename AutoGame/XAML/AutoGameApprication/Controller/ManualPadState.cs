using System.Diagnostics;

namespace AutoGameApprication.Controller
{
    /// <summary>
    /// ゲーム操作画面のコントローラーのボタン（ControllerPad）で、今押している入力。
    /// SwitchController が Manual のレポートを作る時に、キーボードの入力と合わせて送る。UI スレッドだけで使う。
    /// </summary>
    public sealed class ManualPadState
    {
        public const byte Center = 0x80;

        /// <summary>すぐに離しても、この時間は押したままにする（ゲームが押したことに気づけるように）。</summary>
        private static readonly long MinimumPressTicks = Stopwatch.Frequency / 10;

        private readonly HashSet<SwitchButton> _held = new();
        private readonly Dictionary<SwitchButton, long> _until = new();

        public byte LeftX { get; private set; } = Center;
        public byte LeftY { get; private set; } = Center;
        public byte RightX { get; private set; } = Center;
        public byte RightY { get; private set; } = Center;

        public void Press(SwitchButton button)
        {
            _held.Add(button);
            _until[button] = Stopwatch.GetTimestamp() + MinimumPressTicks;
        }

        public void Release(SwitchButton button) => _held.Remove(button);

        /// <summary>スティックを倒す（0x00 = 左・上、0x80 = 真ん中、0xFF = 右・下）。</summary>
        public void Tilt(SwitchButton stick, byte x, byte y)
        {
            if (stick == SwitchButton.LeftStick)
            {
                (LeftX, LeftY) = (x, y);
            }
            else
            {
                (RightX, RightY) = (x, y);
            }
        }

        /// <summary>全部離す（Manual を終えた時や、自動操作に変わった時）。</summary>
        public void Clear()
        {
            _held.Clear();
            _until.Clear();
            Tilt(SwitchButton.LeftStick, Center, Center);
            Tilt(SwitchButton.RightStick, Center, Center);
        }

        public ushort Buttons
        {
            get
            {
                ushort buttons = 0;
                foreach (SwitchButton button in _until.Keys)
                {
                    if (IsPressed(button))
                    {
                        buttons |= button.ToMask();
                    }
                }

                return buttons;
            }
        }

        /// <summary>十字キーの向き（押していなければ HatNone）。</summary>
        public byte Hat =>
            IsPressed(SwitchButton.DpadUp) ? (byte)0x00
            : IsPressed(SwitchButton.DpadRight) ? (byte)0x02
            : IsPressed(SwitchButton.DpadDown) ? (byte)0x04
            : IsPressed(SwitchButton.DpadLeft) ? (byte)0x06
            : SwitchButtonExtensions.HatNone;

        private bool IsPressed(SwitchButton button) =>
            _held.Contains(button) || (_until.TryGetValue(button, out long until) && Stopwatch.GetTimestamp() < until);
    }
}
