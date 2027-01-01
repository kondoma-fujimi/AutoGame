using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace AutoGameApprication.BlueberryQuests
{
    /// <summary>
    /// 課題の一覧（テラリウムで十字キーの右、出てきた欄で R）から、3 つの課題を読む。画面は 1280x720。
    /// 場所は、ソロの通常の課題 3 つの画面（2027/1/1）で合わせた。みんなでする課題の画面は未確認。
    /// </summary>
    public static class QuestScreen
    {
        private static readonly Rect Title = new(715, 52, 300, 40);
        private static readonly Rect FirstText = new(780, 159, 350, 72);
        private const int Pitch = 128;
        private const int Count = 3;

        /// <summary>課題の一覧が出ていなければ null。文が読めない課題は Unknown になる。</summary>
        public static IReadOnlyList<Quest>? Read(Mat frame, IMapLabelReader ocr)
        {
            if (!Text(frame, Title, ocr).Contains("ミッション", StringComparison.Ordinal))
            {
                return null;
            }

            return Enumerable.Range(0, Count)
                .Select(index => QuestText.Parse(Text(frame, new Rect(FirstText.X, FirstText.Y + Pitch * index, FirstText.Width, FirstText.Height), ocr)))
                .ToList();
        }

        private static string Text(Mat frame, Rect area, IMapLabelReader ocr) =>
            string.Concat(ocr.Read(frame, area).Select(label => label.Text)).Replace(" ", string.Empty);
    }
}
