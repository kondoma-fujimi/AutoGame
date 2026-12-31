using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>
    /// 1 枚だけの見まちがいで止まらないよう、続けて見えた時だけ色違い候補とする。
    /// 直前の数枚のうち 2 枚で、近い場所に色違いらしい体が見えたら確定。
    /// </summary>
    public sealed class ShinyConfirmer
    {
        private const int Window = 5;
        private readonly Queue<List<Rect>> _recent = new();

        public FieldDetection? Add(IReadOnlyList<FieldDetection> detections)
        {
            List<FieldDetection> shiny = detections.Where(detection => detection.LooksShiny).ToList();
            FieldDetection? confirmed = shiny.FirstOrDefault(current => _recent.Any(boxes => boxes.Any(box => IsNear(box, current.Box))));
            _recent.Enqueue(shiny.Select(detection => detection.Box).ToList());
            while (_recent.Count >= Window)
            {
                _recent.Dequeue();
            }

            return confirmed;
        }

        public void Clear() => _recent.Clear();

        /// <summary>画面の向きやポケモンが動くので、体 2 つ分までのずれは同じものとみなす。</summary>
        private static bool IsNear(Rect a, Rect b)
        {
            int reach = 2 * Math.Max(Math.Max(a.Width, a.Height), Math.Max(b.Width, b.Height));
            return Math.Abs(a.X + a.Width / 2 - (b.X + b.Width / 2)) <= reach &&
                   Math.Abs(a.Y + a.Height / 2 - (b.Y + b.Height / 2)) <= reach;
        }
    }
}
