using System.Buffers.Binary;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace AutoGameApprication.Controller
{
    /// <summary>
    /// ゲーム操作画面に置く、Switch のコントローラーのボタン。並びは設計資料 AutoGaming.drawio の「Game画面_image」をもとに、左スティックを左（下に十字キー）、右スティックを右に分ける。
    /// Manual 操作中だけマウスで押せる（スティックは 8 方向の矢印を押すか、ドラッグで倒す）。押した入力は Input に入り、SwitchController がキーボードの入力と合わせて送る。
    /// 送っている入力（キーボード・自動操作も）のボタンは水色に光る。
    /// </summary>
    public sealed class ControllerPad : UserControl
    {
        private const double PadWidth = 448;
        private const double PadHeight = 190;
        private const double StickRadius = 40;
        private const double KnobRadius = 22;

        /// <summary>短く押しても見えるように、光らせておく時間。</summary>
        private static readonly long GlowTicks = Stopwatch.Frequency * 3 / 10;

        private static readonly Brush BodyBrush = Frozen("#3B4248");
        private static readonly Brush ButtonBrush = Frozen("#1D2023");
        private static readonly Brush EdgeBrush = Frozen("#0C0E10");
        private static readonly Brush HoverEdgeBrush = Frozen("#8FA0AA");
        private static readonly Brush TextBrush = Frozen("#F4F6F7");
        private static readonly Brush KeyBrush = Frozen("#9FB0BA");
        private static readonly Brush GlowBrush = Frozen("#1597B8");

        private readonly Canvas _canvas = new() { Width = PadWidth, Height = PadHeight };
        private readonly Dictionary<SwitchButton, Shape> _shapes = new();
        private readonly Dictionary<SwitchButton, long> _glowUntil = new();
        private readonly Stick _left;
        private readonly Stick _right;
        private readonly DispatcherTimer _timer;
        private Func<SwitchController?> _controller = () => null;

        /// <summary>最後に送ったレポートと、まだ光らせていないボタン（送ったスレッドから書く）。</summary>
        private readonly object _reportLock = new();
        private byte[]? _report;
        private int _pressedButtons;
        private int _pressedHats;

        public ControllerPad()
        {
            Focusable = false;
            var body = new Border
            {
                Background = BodyBrush,
                BorderBrush = EdgeBrush,
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(6, 4, 6, 4),
                Child = new Viewbox { Stretch = Stretch.Uniform, Child = _canvas }
            };
            Content = body;

            _left = new Stick(this, SwitchButton.LeftStick, 50, 44, "L", "W A S D");
            _right = new Stick(this, SwitchButton.RightStick, 361, 54, "R", "@ ; : ]");

            AddShoulder(SwitchButton.L, 140, 28, "L", "Y");
            AddShoulder(SwitchButton.R, 183, 28, "R", "U");
            AddShoulder(SwitchButton.ZL, 226, 28, "ZL", "I");
            AddShoulder(SwitchButton.ZR, 269, 28, "ZR", "O");
            AddRound(SwitchButton.A, 140, 88, 40, "A", "H");
            AddRound(SwitchButton.B, 183, 88, 40, "B", "J");
            AddRound(SwitchButton.X, 226, 88, 40, "X", "K");
            AddRound(SwitchButton.Y, 269, 88, 40, "Y", "L");

            AddDpad(50, 140);
            AddRound(SwitchButton.LeftStickClick, 318, 128, 38, "L↓", "Q");
            AddRound(SwitchButton.RightStickClick, 366, 128, 38, "R↓", "P");

            AddRound(SwitchButton.Plus, 414, 8, 32, "＋", "T");
            AddRound(SwitchButton.Minus, 414, 54, 32, "－", "R");
            AddRound(SwitchButton.Home, 414, 100, 32, null, "F", "M 0,5 L 6,0 L 12,5 L 10.5,5 L 10.5,11 L 1.5,11 L 1.5,5 Z");
            AddRound(SwitchButton.Capture, 414, 146, 32, null, "G", "M 6,0 A 5.5,5.5 0 1 1 5.99,0 Z", square: true);

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _timer.Tick += (_, _) => Refresh();
            Loaded += (_, _) =>
            {
                SwitchController.AnyReportSent += OnReportSent;
                _timer.Start();
            };
            Unloaded += (_, _) =>
            {
                SwitchController.AnyReportSent -= OnReportSent;
                _timer.Stop();
            };
            Refresh();
        }

        /// <summary>マウスで押している入力。</summary>
        public ManualPadState Input { get; } = new();

        /// <summary>今つないでいるコントローラーを調べる方法を渡す。</summary>
        public void Attach(Func<SwitchController?> controller) => _controller = controller;

        /// <summary>マウスで押せるのは、Manual でつないでいて、自動操作が動いていない時だけ。</summary>
        private bool CanOperate => _controller() is { IsAutomaticMode: false };

        private void OnReportSent(object? sender, ControllerReportEventArgs e)
        {
            lock (_reportLock)
            {
                _report = e.Report;
                if (e.Report is not { } report)
                {
                    return;
                }

                _pressedButtons |= BinaryPrimitives.ReadUInt16LittleEndian(report);
                if (report[2] < SwitchButtonExtensions.HatNone)
                {
                    _pressedHats |= 1 << report[2];
                }
            }
        }

        private void Refresh()
        {
            bool connected = _controller() is not null;
            bool operate = CanOperate;
            if (!operate)
            {
                Input.Clear();
            }

            _canvas.IsHitTestVisible = operate;
            _canvas.Opacity = connected ? 1 : 0.45;
            ToolTip = !connected ? "「Manual」を押してつなぐと、ここのボタンとキーボードで操作できます"
                : operate ? null
                : "自動操作中です。押しているボタンが光ります";

            byte[]? report;
            int buttons;
            int hats;
            lock (_reportLock)
            {
                report = _report;
                (buttons, hats) = (_pressedButtons, _pressedHats);
                (_pressedButtons, _pressedHats) = (0, 0);
            }

            long now = Stopwatch.GetTimestamp();
            foreach ((SwitchButton button, Shape shape) in _shapes)
            {
                bool pressed = button switch
                {
                    SwitchButton.DpadUp => (hats & 0b10000011) != 0,
                    SwitchButton.DpadRight => (hats & 0b00001110) != 0,
                    SwitchButton.DpadDown => (hats & 0b00111000) != 0,
                    SwitchButton.DpadLeft => (hats & 0b11100000) != 0,
                    _ => (buttons & button.ToMask()) != 0
                };
                if (pressed)
                {
                    _glowUntil[button] = now + GlowTicks;
                }

                shape.Fill = _glowUntil.TryGetValue(button, out long until) && now < until ? GlowBrush : ButtonBrush;
            }

            _left.Show(report?[3] ?? ManualPadState.Center, report?[4] ?? ManualPadState.Center);
            _right.Show(report?[5] ?? ManualPadState.Center, report?[6] ?? ManualPadState.Center);
        }

        private void AddShoulder(SwitchButton button, double x, double y, string text, string key) =>
            AddButton(button, x, y, 40, 40, Geometry.Parse("M 0,14 A 14,14 0 0 1 14,0 L 26,0 A 14,14 0 0 1 40,14 L 40,36 A 4,4 0 0 1 36,40 L 4,40 A 4,4 0 0 1 0,36 Z"), text, key);

        private void AddRound(SwitchButton button, double x, double y, double size, string? text, string key, string? icon = null, bool square = false) =>
            AddButton(
                button, x, y, size, size,
                square ? new RectangleGeometry(new Rect(0, 0, size, size), 6, 6) : new EllipseGeometry(new Rect(0, 0, size, size)),
                text, key, icon);

        private void AddButton(SwitchButton button, double x, double y, double width, double height, Geometry outline, string? text, string key, string? icon = null)
        {
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            if (icon is not null)
            {
                labels.Children.Add(new Path { Data = Geometry.Parse(icon), Fill = TextBrush, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 1) });
            }
            else
            {
                labels.Children.Add(Label(text!, width >= 40 ? 15 : 13, TextBrush, FontWeights.Bold));
            }

            if (key.Length > 0)
            {
                labels.Children.Add(Label(key, 8.5, KeyBrush, FontWeights.Normal));
            }

            var grid = AddPressable(button, outline, new Grid { Width = width, Height = height });
            labels.IsHitTestVisible = false;
            grid.Children.Add(labels);
            Place(grid, x, y);
        }

        /// <summary>十字キー（つながった 1 つの十字に見えるように、下に十字を敷いて 4 方向を重ねる）。</summary>
        private void AddDpad(double centerX, double centerY)
        {
            const double Arm = 28;
            const double Half = Arm / 2;
            var center = new Rectangle { Width = Arm, Height = Arm, Fill = ButtonBrush, IsHitTestVisible = false };
            Add(SwitchButton.DpadUp, centerX - Half, centerY - Half - Arm, "B", "M 14,6 L 19,13 L 9,13 Z", VerticalAlignment.Bottom, HorizontalAlignment.Center);
            Add(SwitchButton.DpadDown, centerX - Half, centerY + Half, "V", "M 14,22 L 19,15 L 9,15 Z", VerticalAlignment.Top, HorizontalAlignment.Center);
            Add(SwitchButton.DpadLeft, centerX - Half - Arm, centerY - Half, "C", "M 6,14 L 13,9 L 13,19 Z", VerticalAlignment.Center, HorizontalAlignment.Right);
            Add(SwitchButton.DpadRight, centerX + Half, centerY - Half, "N", "M 22,14 L 15,9 L 15,19 Z", VerticalAlignment.Center, HorizontalAlignment.Left);
            Place(center, centerX - Half, centerY - Half);

            void Add(SwitchButton button, double x, double y, string key, string arrow, VerticalAlignment vertical, HorizontalAlignment horizontal)
            {
                Grid grid = AddPressable(button, new RectangleGeometry(new Rect(0, 0, Arm, Arm), 3, 3), new Grid { Width = Arm, Height = Arm });
                grid.Children.Add(new Path { Data = Geometry.Parse(arrow), Fill = TextBrush, IsHitTestVisible = false });
                TextBlock label = Label(key, 8.5, KeyBrush, FontWeights.Normal);
                label.VerticalAlignment = vertical;
                label.HorizontalAlignment = horizontal;
                label.Margin = new Thickness(3, 1, 3, 1);
                label.IsHitTestVisible = false;
                grid.Children.Add(label);
                Place(grid, x, y);
            }
        }

        /// <summary>押している間だけ入力になるボタン。</summary>
        private Grid AddPressable(SwitchButton button, Geometry outline, Grid grid)
        {
            var shape = new Path { Data = outline, Fill = ButtonBrush, Stroke = EdgeBrush, StrokeThickness = 1.5 };
            _shapes[button] = shape;
            grid.Children.Add(shape);
            grid.Cursor = Cursors.Hand;
            grid.ToolTip = button.ToDisplayName();
            grid.MouseEnter += (_, _) => shape.Stroke = HoverEdgeBrush;
            grid.MouseLeave += (_, _) => shape.Stroke = EdgeBrush;
            grid.MouseLeftButtonDown += (_, e) =>
            {
                if (CanOperate && grid.CaptureMouse())
                {
                    Input.Press(button);
                }

                e.Handled = true;
            };
            grid.MouseLeftButtonUp += (_, _) => grid.ReleaseMouseCapture();
            // ほかの画面へ切り替わった時も LostMouseCapture が来るので、押しっぱなしにならない。
            grid.LostMouseCapture += (_, _) => Input.Release(button);
            return grid;
        }

        private void Place(UIElement element, double x, double y)
        {
            Canvas.SetLeft(element, x);
            Canvas.SetTop(element, y);
            _canvas.Children.Add(element);
        }

        private static TextBlock Label(string text, double size, Brush brush, FontWeight weight) => new()
        {
            Text = text,
            FontSize = size,
            FontWeight = weight,
            Foreground = brush,
            HorizontalAlignment = HorizontalAlignment.Center,
            LineHeight = size * 1.15,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight
        };

        private static Brush Frozen(string color)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }

        /// <summary>ドラッグした向きと大きさに倒れ、離すと真ん中に戻るスティック。</summary>
        private sealed class Stick
        {
            private readonly TranslateTransform _offset = new();
            private readonly Ellipse _knob;

            public Stick(ControllerPad pad, SwitchButton stick, double centerX, double centerY, string text, string key)
            {
                double size = StickRadius * 2;
                var grid = new Grid { Width = size, Height = size, Cursor = Cursors.SizeAll, ToolTip = $"{stick.ToDisplayName()}（矢印を押すか、ドラッグで倒す）" };
                grid.Children.Add(new Ellipse { Fill = EdgeBrush, Stroke = HoverEdgeBrush, StrokeThickness = 1 });
                for (int angle = 0; angle < 360; angle += 45)
                {
                    grid.Children.Add(new Path
                    {
                        Data = Geometry.Parse("M 40,3 L 45,10 L 35,10 Z"),
                        Fill = KeyBrush,
                        RenderTransform = new RotateTransform(angle, StickRadius, StickRadius)
                    });
                }

                _knob = new Ellipse { Width = KnobRadius * 2, Height = KnobRadius * 2, Fill = ButtonBrush, Stroke = HoverEdgeBrush, StrokeThickness = 2 };
                var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                labels.Children.Add(Label(text, 14, TextBrush, FontWeights.Bold));
                labels.Children.Add(Label(key, 8, KeyBrush, FontWeights.Normal));
                var top = new Grid { RenderTransform = _offset, IsHitTestVisible = false };
                top.Children.Add(_knob);
                top.Children.Add(labels);
                grid.Children.Add(top);

                Point pressed = default;
                bool dragging = false;

                void Tilt(MouseEventArgs e)
                {
                    Point point = e.GetPosition(grid);
                    dragging = dragging || (point - pressed).Length > 3;
                    Vector vector = (point - new Point(StickRadius, StickRadius)) / (StickRadius - 8);
                    if (!dragging && vector.Length * (StickRadius - 8) > KnobRadius)
                    {
                        // 矢印を押しただけなら、一番近い 8 方向（斜めも含む）へちょうどいっぱいに倒す。
                        double angle = Math.Round(Math.Atan2(vector.Y, vector.X) / (Math.PI / 4)) * (Math.PI / 4);
                        vector = new Vector(Math.Cos(angle), Math.Sin(angle));
                    }

                    if (vector.Length > 1)
                    {
                        vector.Normalize();
                    }

                    pad.Input.Tilt(stick, ToByte(vector.X), ToByte(vector.Y));
                }

                grid.MouseLeftButtonDown += (_, e) =>
                {
                    if (pad.CanOperate && grid.CaptureMouse())
                    {
                        pressed = e.GetPosition(grid);
                        dragging = false;
                        Tilt(e);
                    }

                    e.Handled = true;
                };
                grid.MouseMove += (_, e) =>
                {
                    if (grid.IsMouseCaptured)
                    {
                        Tilt(e);
                    }
                };
                grid.MouseLeftButtonUp += (_, _) => grid.ReleaseMouseCapture();
                grid.LostMouseCapture += (_, _) => pad.Input.Tilt(stick, ManualPadState.Center, ManualPadState.Center);
                pad.Place(grid, centerX - StickRadius, centerY - StickRadius);
            }

            /// <summary>送っている向きに倒して見せる。</summary>
            public void Show(byte x, byte y)
            {
                _offset.X = (x - ManualPadState.Center) / 128.0 * (StickRadius - KnobRadius);
                _offset.Y = (y - ManualPadState.Center) / 128.0 * (StickRadius - KnobRadius);
                _knob.Fill = x == ManualPadState.Center && y == ManualPadState.Center ? ButtonBrush : GlowBrush;
            }

            private static byte ToByte(double value) =>
                (byte)Math.Clamp(ManualPadState.Center + (int)Math.Round(value * 128), 0, 255);
        }
    }
}
