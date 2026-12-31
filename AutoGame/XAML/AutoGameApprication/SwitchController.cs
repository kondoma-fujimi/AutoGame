using System.Buffers.Binary;
using System.IO;
using System.IO.Ports;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using AutoGameApprication.Controller;

namespace AutoGameApprication
{
    public sealed class SwitchController : IDisposable
    {
        private const int HatNone = 0x08;
        private readonly SerialPort _serialPort;
        private readonly string _portName;
        private readonly ManualPadState? _pad;
        private readonly object _sendLock = new();
        private byte[]? _lastLoggedReport;
        private bool _automaticMode;
        private readonly DispatcherTimer _timer = new()
        {
            Interval = TimeSpan.FromMilliseconds(20)
        };

        /// <param name="pad">画面のコントローラーのボタン。Manual 操作でキーボードの入力と合わせて送る。</param>
        public SwitchController(string portName, ManualPadState? pad = null)
        {
            _portName = portName;
            _pad = pad;
            _serialPort = new SerialPort(portName, 115200)
            {
                DataBits = 8,
                Parity = Parity.None,
                StopBits = StopBits.One,
                Handshake = Handshake.None,
                WriteTimeout = 500
            };
            _timer.Tick += SendReport;
        }

        public event EventHandler? Disconnected;

        /// <summary>
        /// Manual 操作のレポートを送るたび（20ms 毎、UI スレッド）に呼ばれる。ルートの記録に使う。
        /// 自動操作中は呼ばれない。
        /// </summary>
        public event EventHandler<byte[]>? ManualReportSent;

        /// <summary>
        /// どの SwitchController からでも、コントローラーへレポートを送るたびに呼ばれる（Manual・自動操作の両方）。
        /// 送ったスレッド（UI スレッドまたは自動操作のスレッド）でそのまま呼ばれるので、重い処理はしないこと。
        /// 接続を閉じたときは Report が null で呼ばれる。AI 学習用の記録（Dataset/GameplayRecorder）に使う。
        /// </summary>
        public static event EventHandler<ControllerReportEventArgs>? AnyReportSent;

        /// <summary>自動操作中（Manual の入力を送っていない）かどうか。</summary>
        public bool IsAutomaticMode => _automaticMode;

        public void Start()
        {
            try
            {
                if (!SerialPort.GetPortNames().Contains(_portName, StringComparer.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"{_portName}ポートが見つかりませんでした。");
                }

                _serialPort.Open();
                _timer.Start();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void SendReport(object? sender, EventArgs e)
        {
            try
            {
                if (_automaticMode)
                {
                    return;
                }

                // AutoGameのウィンドウがアクティブな時だけキーボード操作を反映する。
                // 非アクティブ時はニュートラルを送り、押しっぱなしのまま切り替えた入力も解放する。
                byte[] report = IsAppForeground()
                    ? BuildManualReport()
                    : BuildReport(0, HatNone, 0x80, 0x80, 0x80, 0x80);
                SendReport(report);
                ManualReportSent?.Invoke(this, report);
            }
            catch (Exception exception)
            {
                AppLog.Write($"シリアル送信エラー ({_portName}): {exception.Message}");
                Dispose();
                Disconnected?.Invoke(this, EventArgs.Empty);
                MessageBox.Show($"コントローラー通信を終了しました。\n{exception.Message}", "通信エラー", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

        }

        public void SendAutomaticReport(ushort buttons, byte hat = HatNone, byte leftX = 0x80,
            byte leftY = 0x80, byte rightX = 0x80, byte rightY = 0x80)
        {
            byte[] report = BuildReport(buttons, hat, leftX, leftY, rightX, rightY);
            SendReport(report);
        }

        public void EnterAutomaticMode()
        {
            lock (_sendLock)
            {
                _automaticMode = true;
                SendReport(BuildReport(0, HatNone, 0x80, 0x80, 0x80, 0x80));
            }
        }

        public void ExitAutomaticMode()
        {
            lock (_sendLock)
            {
                try
                {
                    SendReport(BuildReport(0, HatNone, 0x80, 0x80, 0x80, 0x80));
                }
                finally
                {
                    // 機器が抜けて送れない時も戻す。次の 20ms の送信で切断に気づき、Disconnected を知らせる。
                    _automaticMode = false;
                }
            }
        }

        /// <summary>
        /// 右スティックを右 50ms・左 50ms 倒す（スリープ防止用）。ボタンやスティックを押している最中なら何もせずに false を返す。
        /// 送り終わるまで _sendLock を持つので、Manual や自動操作の入力は、終わってから続く（0.2 秒ほど）。
        /// </summary>
        public bool TryNudgeRightStick()
        {
            lock (_sendLock)
            {
                if (_lastLoggedReport is { } last && !IsNeutral(last))
                {
                    return false;
                }

                try
                {
                    SendReport(BuildReport(0, HatNone, 0x80, 0x80, 0xFF, 0x80));
                    Thread.Sleep(50);
                    SendReport(BuildReport(0, HatNone, 0x80, 0x80, 0x80, 0x80));
                    Thread.Sleep(100);
                    SendReport(BuildReport(0, HatNone, 0x80, 0x80, 0x00, 0x80));
                    Thread.Sleep(50);
                }
                finally
                {
                    SendReport(BuildReport(0, HatNone, 0x80, 0x80, 0x80, 0x80));
                }

                return true;
            }
        }

        public void ReleaseAutomaticInputs()
        {
            SendAutomaticReport(0);
        }

        private void SendReport(byte[] report)
        {
            lock (_sendLock)
            {
                if (!_serialPort.IsOpen)
                {
                    throw new InvalidOperationException($"{_portName}ポートが開かれていません。");
                }

                _serialPort.Write(report, 0, report.Length);
                RaiseAnyReportSent(report, _automaticMode);
                if (_lastLoggedReport is null || !_lastLoggedReport.SequenceEqual(report))
                {
                    AppLog.Write($"コントローラー信号 ({_portName}): {Convert.ToHexString(report)}");
                    _lastLoggedReport = report;
                }
            }
        }

        private byte[] BuildManualReport()
        {
            ushort buttons = 0;
            AddButton(ref buttons, "H", 1 << 2);
            AddButton(ref buttons, "J", 1 << 1);
            AddButton(ref buttons, "K", 1 << 3);
            AddButton(ref buttons, "L", 1 << 0);
            AddButton(ref buttons, "Y", 1 << 4);
            AddButton(ref buttons, "U", 1 << 5);
            AddButton(ref buttons, "I", 1 << 6);
            AddButton(ref buttons, "O", 1 << 7);
            AddButton(ref buttons, "T", 1 << 9);
            AddButton(ref buttons, "R", 1 << 8);
            AddButton(ref buttons, "Q", 1 << 10);
            AddButton(ref buttons, "P", 1 << 11);
            AddButton(ref buttons, "F", 1 << 12);
            AddButton(ref buttons, "G", 1 << 13);

            // 十字キー: C=左, V=下, B=上, N=右
            byte hat = IsKeyPressed('B') ? (byte)0x00
                : IsKeyPressed('N') ? (byte)0x02
                : IsKeyPressed('V') ? (byte)0x04
                : IsKeyPressed('C') ? (byte)0x06
                : (byte)HatNone;

            byte leftX = IsKeyPressed(0x41) ? (byte)0x00 : IsKeyPressed(0x44) ? (byte)0xFF : (byte)0x80;
            byte leftY = IsKeyPressed(0x57) ? (byte)0x00 : IsKeyPressed(0x53) ? (byte)0xFF : (byte)0x80;
            // 右スティック（JIS配列）: ';'=左, ']'=右, '@'=上, ':'=下
            byte rightX = IsKeyPressed(0xBB) ? (byte)0x00 : IsKeyPressed(0xDD) ? (byte)0xFF : (byte)0x80;
            byte rightY = IsKeyPressed(0xC0) ? (byte)0x00 : IsKeyPressed(0xBA) ? (byte)0xFF : (byte)0x80;

            if (_pad is not null)
            {
                // キーボードを押している向きを優先し、押していなければ画面のボタンの入力を使う。
                buttons |= _pad.Buttons;
                hat = hat == HatNone ? _pad.Hat : hat;
                if (leftX == 0x80 && leftY == 0x80)
                {
                    (leftX, leftY) = (_pad.LeftX, _pad.LeftY);
                }

                if (rightX == 0x80 && rightY == 0x80)
                {
                    (rightX, rightY) = (_pad.RightX, _pad.RightY);
                }
            }

            return BuildReport(buttons, hat, leftX, leftY, rightX, rightY);
        }

        /// <summary>何も押していない（スティックも中央の）レポートか。</summary>
        public static bool IsNeutral(byte[] report) =>
            report.AsSpan().SequenceEqual(BuildReport(0, HatNone, 0x80, 0x80, 0x80, 0x80));

        private static byte[] BuildReport(ushort buttons, byte hat, byte leftX, byte leftY, byte rightX, byte rightY)
        {
            byte[] report = new byte[8];
            BinaryPrimitives.WriteUInt16LittleEndian(report, buttons);
            report[2] = hat;
            report[3] = leftX;
            report[4] = leftY;
            report[5] = rightX;
            report[6] = rightY;
            report[7] = 0;
            return report;
        }

        private static void AddButton(ref ushort buttons, string key, int mask)
        {
            if (IsKeyPressed((int)key[0]))
            {
                buttons |= (ushort)mask;
            }
        }

        private static bool IsAppForeground()
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero)
            {
                return false;
            }

            GetWindowThreadProcessId(foreground, out uint processId);
            return processId == (uint)Environment.ProcessId;
        }

        private static bool IsKeyPressed(int virtualKey)
        {
            return (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
        }

        private void RaiseAnyReportSent(byte[]? report, bool automatic)
        {
            try
            {
                AnyReportSent?.Invoke(this, new ControllerReportEventArgs(report, automatic));
            }
            catch (Exception exception)
            {
                // 記録側の失敗でコントローラー操作を止めない
                AppLog.Write($"入力記録エラー: {exception.Message}");
            }
        }

        public void Dispose()
        {
            _timer.Stop();
            RaiseAnyReportSent(null, false);
            try
            {
                _serialPort.Dispose();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // 機器が抜けていると、閉じる時にも失敗することがある。アプリは止めない。
                AppLog.Write($"{_portName}を閉じる時にエラーになりました: {exception.Message}");
            }
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    }

    /// <summary>SwitchController.AnyReportSent の内容。</summary>
    public sealed class ControllerReportEventArgs : EventArgs
    {
        public ControllerReportEventArgs(byte[]? report, bool isAutomatic)
        {
            Report = report;
            IsAutomatic = isAutomatic;
        }

        /// <summary>送った 8 バイトのレポート。接続を閉じたときは null。</summary>
        public byte[]? Report { get; }

        /// <summary>自動操作（AUTO・キャラクター移動・ステップ実行など）が送ったレポートなら true。</summary>
        public bool IsAutomatic { get; }
    }
}
