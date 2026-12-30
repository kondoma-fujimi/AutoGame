using System.Windows;

namespace AutoGameApprication.Layout
{
    /// <summary>1 画面に並べる場所。</summary>
    public enum LayoutSlot
    {
        /// <summary>左上：ゲーム画面。</summary>
        Game,

        /// <summary>左下：ログ出力（開いている時だけ。閉じていればゲーム画面が下まで広がる）。</summary>
        Log,

        /// <summary>右上：AUTO（自動孵化）。</summary>
        Auto,

        /// <summary>右下：ゲーム操作。</summary>
        Control
    }

    /// <summary>並べる場所が決まっている画面。</summary>
    public interface ISlotWindow
    {
        LayoutSlot Slot { get; }
    }

    /// <summary>
    /// ゲーム画面・ログ・AUTO・ゲーム操作を、重ならずに 1 画面へ収める並べ方。
    /// 左に大きくゲーム画面（ログを開いている時はその下にログ）、右の列に AUTO とゲーム操作。画面が小さければ中身も Scale 倍に縮める。
    /// 実際の画面（WindowArranger）と動画（AppScreenComposer）で同じ並べ方を使う。
    /// </summary>
    public sealed record WindowLayout(Rect Game, Rect Log, Rect Auto, Rect Control, double Scale)
    {
        // 中身を縮めずに並べられる大きさ。これより小さい画面では縮める。
        private const double FullWidth = 1500;
        private const double FullHeight = 1000;

        // 右の列と、それぞれの画面に要る大きさ（中身を縮めない時）。
        private const double SideMinWidth = 540;
        private const double SideWidthRatio = 0.3;
        private const double AutoMinHeight = 512;
        private const double LogMinHeight = 225;

        // 赤い額縁（Themes/DexTheme.xaml の DexWindowStyle）の幅と高さ。
        private const double FrameWidth = 48;
        private const double FrameHeight = 76;

        // Windows のタイトルバーと枠の幅と高さ。
        private const double TitleBarWidth = 16;
        private const double TitleBarHeight = 39;

        /// <param name="area">並べる範囲（タスクバーを除いた画面）。</param>
        /// <param name="withLog">ログを開いているか。</param>
        public static WindowLayout Compute(Rect area, bool withLog)
        {
            double scale = Math.Min(1, Math.Min(area.Width / FullWidth, area.Height / FullHeight));
            double chromeWidth = FrameWidth * scale + TitleBarWidth;
            double chromeHeight = FrameHeight * scale + TitleBarHeight;

            // ゲーム画面は、右の列とログの場所を残して一番大きい 16:9 にする。
            double leftLimit = area.Width - Math.Max(SideMinWidth * scale, area.Width * SideWidthRatio);
            double gameHeight = Math.Min(
                (leftLimit - chromeWidth) * 9 / 16 + chromeHeight,
                area.Height - (withLog ? LogMinHeight * scale : 0));
            double left = Math.Floor(Math.Min(leftLimit, (gameHeight - chromeHeight) * 16 / 9 + chromeWidth));
            gameHeight = withLog ? Math.Floor(gameHeight) : area.Height;

            double autoHeight = Math.Floor(Math.Max(AutoMinHeight * scale, area.Height * 0.5));
            double right = area.Width - left;
            return new WindowLayout(
                new Rect(area.X, area.Y, left, gameHeight),
                new Rect(area.X, area.Y + gameHeight, left, area.Height - gameHeight),
                new Rect(area.X + left, area.Y, right, autoHeight),
                new Rect(area.X + left, area.Y + autoHeight, right, area.Height - autoHeight),
                scale);
        }

        /// <summary>
        /// 同じ並べ方のまま、Windows のタイトルバーと枠を除いてすき間を詰め、canvas の中央にいっぱいの大きさで置く（動画用）。
        /// </summary>
        public WindowLayout WithoutTitleBars(Size canvas)
        {
            double left = Game.Width - TitleBarWidth;
            double right = Auto.Width - TitleBarWidth;
            double game = Game.Height - TitleBarHeight;
            double auto = Auto.Height - TitleBarHeight;
            // 右の列は 2 段、左の列はログが無ければ 1 段なので、高さは右の列にそろえる。
            double height = Auto.Height + Control.Height - 2 * TitleBarHeight;
            game = Log.Height > 0 ? game : height;
            double zoom = Math.Min(canvas.Width / (left + right), canvas.Height / height);
            double x = (canvas.Width - (left + right) * zoom) / 2;
            double y = (canvas.Height - height * zoom) / 2;
            Rect Place(double px, double py, double width, double heightHere) =>
                new(x + px * zoom, y + py * zoom, width * zoom, heightHere * zoom);
            return new WindowLayout(
                Place(0, 0, left, game),
                Place(0, game, left, height - game),
                Place(left, 0, right, auto),
                Place(left, auto, right, height - auto),
                Scale);
        }

        public Rect this[LayoutSlot slot] => slot switch
        {
            LayoutSlot.Game => Game,
            LayoutSlot.Log => Log,
            LayoutSlot.Auto => Auto,
            _ => Control
        };
    }
}
