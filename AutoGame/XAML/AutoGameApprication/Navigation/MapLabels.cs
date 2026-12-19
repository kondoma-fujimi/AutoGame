using OpenCvSharp;

namespace AutoGameApprication.Navigation
{
    /// <summary>マップ画面に出ている文字（エリア名・町の名前など）1 つ。Bounds は 1280x720 基準の画面座標。</summary>
    public readonly record struct MapLabel(string Text, Rect Bounds)
    {
        public Point2d Center => new(Bounds.X + Bounds.Width / 2.0, Bounds.Y + Bounds.Height / 2.0);
    }

    /// <summary>
    /// マップ画面の文字を読む。アプリでは Windows の文字認識（WindowsOcrLabelReader）、
    /// 確認ツールではシミュレーション用の読み取りを使う。
    /// </summary>
    public interface IMapLabelReader
    {
        /// <summary>読み取りに使えるか（日本語の文字認識が入っていないときなどは false）。</summary>
        bool IsAvailable { get; }

        /// <summary>baseBgr（1280x720 の BGR）の area の中の文字を読む。</summary>
        IReadOnlyList<MapLabel> Read(Mat baseBgr, Rect area);
    }
}
