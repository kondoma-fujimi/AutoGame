using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AutoGameApprication.Layout;
using OpenCvSharp;
using Rect = OpenCvSharp.Rect;
using Window = System.Windows.Window;

namespace AutoGameApprication.Recording
{
    /// <summary>
    /// 録画用に、アプリの画面（ゲーム画面・ログ・AUTO・ゲーム操作）を 1 枚の 1920x1080 にまとめる。
    /// パソコンの画面を撮るのではなくアプリの画面だけを描くので、ほかのソフトや通知は入らず、画面が隠れていても映る。
    /// 並べ方は実際の画面と同じ（WindowLayout）。ゲームの映像は毎回新しい画像を入れ、ほかの画面は 1 枚ずつ順に描き直す（ゲーム操作は 1 秒に 4 回）。
    /// </summary>
    public sealed class AppScreenComposer
    {
        private const int Width = 1920;
        private const int Height = 1080;
        private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(125);
        private static readonly Scalar Background = new(20, 16, 14);


        /// <summary>描き直す順番。ゲーム操作は、押したボタンが光るのを映すため多めに描く。</summary>
        private static readonly LayoutSlot[] Slots =
        {
            LayoutSlot.Game, LayoutSlot.Control, LayoutSlot.Auto, LayoutSlot.Control, LayoutSlot.Log, LayoutSlot.Control
        };

        private readonly MainWindow _mainWindow;
        private readonly DispatcherTimer _timer;
        private readonly object _lock = new();
        private readonly Dictionary<LayoutSlot, RenderTargetBitmap> _bitmaps = new();

        // _lock で守る
        private Mat? _screen;
        private Rect _gameArea;

        /// <summary>前に額縁を描いた時のゲーム画面の大きさ（変わらなければ描き直さない）。</summary>
        private System.Windows.Size _gameWindowSize;

        private WindowLayout? _places;

        /// <summary>次に描き直す画面（Slots の番号）。</summary>
        private int _next;

        public AppScreenComposer(MainWindow mainWindow)
        {
            _mainWindow = mainWindow;
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = RefreshInterval };
            _timer.Tick += (_, _) => Refresh();
            _timer.Start();
        }

        public void Stop() => _timer.Stop();

        /// <summary>まとめた画面のコピーを返す（LatestFrameCopier）。録画のスレッドから呼ぶ。まだ描いていなければ false。</summary>
        public bool TryCopyFrame(ref long lastFrameNumber, out Mat? frame)
        {
            Rect gameArea;
            lock (_lock)
            {
                frame = _screen?.Clone();
                gameArea = _gameArea;
            }

            if (frame is null)
            {
                return false;
            }

            long gameFrame = -1;
            if (gameArea.Width > 0 && _mainWindow.TryCopyLatestFrame(ref gameFrame, out Mat? game) && game is not null)
            {
                using (game)
                using (var place = new Mat(frame, gameArea))
                {
                    Cv2.Resize(game, place, place.Size(), interpolation: InterpolationFlags.Area);
                }
            }

            lastFrameNumber++;
            return true;
        }

        private void Refresh()
        {
            if (!VideoRecorder.IsAnyActive)
            {
                lock (_lock)
                {
                    _screen?.Dispose();
                    _screen = null;
                }

                _gameWindowSize = default;
                return;
            }

            try
            {
                Draw();
            }
            catch (Exception exception)
            {
                // 描けなくても録画と自動操作は続ける（前に描いた画面のまま映る）。
                AppLog.Write($"録画用にアプリの画面を描けませんでした: {exception.Message}");
                _timer.Stop();
            }
        }

        /// <summary>1 回に 1 画面だけ描き直す（全部まとめて描くと、ゲーム画面の映像が一瞬止まるため）。最初の 1 回は全部描く。</summary>
        private void Draw()
        {
            Mat screen;
            Rect gameArea;
            LayoutSlot[] slots;
            WindowLayout places = WindowArranger.Current().WithoutTitleBars(new System.Windows.Size(Width, Height));
            if (places != _places)
            {
                // ログを開いた・閉じたなどで並び方が変わったら、全部描き直す。
                _places = places;
                _gameWindowSize = default;
                lock (_lock)
                {
                    _screen?.Dispose();
                    _screen = null;
                }
            }

            lock (_lock)
            {
                screen = _screen?.Clone() ?? new Mat(Height, Width, MatType.CV_8UC3, Background);
                gameArea = _gameArea;
                slots = _screen is null ? Slots.Distinct().ToArray() : new[] { Slots[_next] };
            }

            _next = (_next + 1) % Slots.Length;
            foreach (LayoutSlot slot in slots)
            {
                Rect? area = DrawWindow(slot, screen);
                if (slot == LayoutSlot.Game)
                {
                    gameArea = area ?? default;
                }
            }

            lock (_lock)
            {
                _screen?.Dispose();
                _screen = screen;
                _gameArea = gameArea;
            }
        }

        /// <summary>その場所の画面を描く。ゲーム画面なら、映像が映る場所を返す。画面が開いていなければ背景だけにする。</summary>
        private Rect? DrawWindow(LayoutSlot slot, Mat screen)
        {
            System.Windows.Rect place = _places![slot];
            if (place.Width < 1 || place.Height < 1)
            {
                return null;
            }

            screen.Rectangle(new Rect((int)place.X, (int)place.Y, (int)place.Width, (int)place.Height), Background, -1);
            Window? window = Application.Current.Windows.OfType<Window>()
                .FirstOrDefault(item => item is ISlotWindow target && target.Slot == slot && item.IsVisible && item.WindowState != WindowState.Minimized);
            if (window is null || VisualTreeHelper.GetChildrenCount(window) == 0 || VisualTreeHelper.GetChild(window, 0) is not FrameworkElement root)
            {
                return null;
            }

            System.Windows.Size size = root.TransformToAncestor(window).TransformBounds(new System.Windows.Rect(root.RenderSize)).Size;
            if (size.Width < 1 || size.Height < 1)
            {
                return null;
            }

            double zoom = Math.Min(place.Width / size.Width, place.Height / size.Height);
            int width = Math.Max(1, (int)(size.Width * zoom));
            int height = Math.Max(1, (int)(size.Height * zoom));
            int x = (int)(place.X + (place.Width - width) / 2);
            int y = (int)(place.Y + (place.Height - height) / 2);

            // ゲーム画面は映像を後から重ねるので、額縁は大きさが変わった時だけ描く。
            bool draw = slot != LayoutSlot.Game || size != _gameWindowSize;
            RenderTargetBitmap bitmap = BitmapFor(slot, width, height, zoom, ref draw);
            if (draw)
            {
                bitmap.Clear();
                bitmap.Render(window);
            }

            CopyTo(bitmap, screen, new Rect(x, y, width, height));
            if (slot != LayoutSlot.Game)
            {
                return null;
            }

            _gameWindowSize = size;
            return GameArea(x, y, zoom) & new Rect(0, 0, Width, Height);
        }

        private RenderTargetBitmap BitmapFor(LayoutSlot slot, int width, int height, double zoom, ref bool draw)
        {
            if (_bitmaps.TryGetValue(slot, out RenderTargetBitmap? bitmap) && bitmap.PixelWidth == width && bitmap.PixelHeight == height)
            {
                return bitmap;
            }

            draw = true;
            bitmap = new RenderTargetBitmap(width, height, 96 * zoom, 96 * zoom, PixelFormats.Pbgra32);
            _bitmaps[slot] = bitmap;
            return bitmap;
        }

        /// <summary>まとめた画面の中で、ゲームの映像が映る場所。</summary>
        private Rect GameArea(int x, int y, double zoom)
        {
            System.Windows.Rect bounds = _mainWindow.GameScreenBounds;
            return bounds.IsEmpty
                ? default
                : new Rect(
                    x + (int)Math.Round(bounds.X * zoom),
                    y + (int)Math.Round(bounds.Y * zoom),
                    (int)Math.Round(bounds.Width * zoom),
                    (int)Math.Round(bounds.Height * zoom));
        }

        private static void CopyTo(BitmapSource bitmap, Mat screen, Rect place)
        {
            using var bgra = new Mat(place.Height, place.Width, MatType.CV_8UC4);
            bitmap.CopyPixels(Int32Rect.Empty, bgra.Data, (int)(bgra.Step() * bgra.Rows), (int)bgra.Step());
            using var target = new Mat(screen, place);
            Cv2.CvtColor(bgra, target, ColorConversionCodes.BGRA2BGR);
        }
    }
}
