using System.IO;
using System.Text.Json;
using OpenCvSharp;

namespace AutoGameApprication.Navigation
{
    /// <summary>名前を確かめた地点 1 つ（地図画像の座標）。</summary>
    public sealed class LearnedPlace
    {
        public double X { get; set; }
        public double Y { get; set; }

        /// <summary>この位置で名前を確かめた回数。</summary>
        public int Count { get; set; }

        public DateTime LastSeen { get; set; } = DateTime.Now;
    }

    /// <summary>縮尺ごとの、スティックの速さと画面が止まるまでの時間。</summary>
    public sealed class LearnedMotion
    {
        /// <summary>スティックを全部倒したとき、マップが 1px 動くのにかかる時間（ms）。</summary>
        public double FullMsPerPixel { get; set; }

        /// <summary>スティックを半分倒したとき、マップが 1px 動くのにかかる時間（ms）。</summary>
        public double HalfMsPerPixel { get; set; }

        /// <summary>スティックを離してから画面が止まるまでの時間（ms、遅れ・慣性込み）。</summary>
        public double SettleMilliseconds { get; set; }

        /// <summary>地図画像と重ねて分かった、この縮尺の本当の倍率。</summary>
        public double Scale { get; set; }

        public int Runs { get; set; }
    }

    /// <summary>
    /// そらをとぶのたびに分かったことを覚えておく（次からは最初から使う）。
    /// ・Places: カーソルを合わせて札の名前を読んだアイコンの位置（地点一覧の名前 → 地図画像の座標）。
    /// ・Motion: 縮尺ごとのスティックの速さ・画面が止まるまでの時間・本当の倍率。
    /// アプリでは %LOCALAPPDATA%\AutoGame\map_learning.json に保存する。
    /// </summary>
    public sealed class MapLearning
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        public Dictionary<string, LearnedPlace> Places { get; set; } = new();

        public Dictionary<string, LearnedMotion> Motion { get; set; } = new();

        /// <summary>保存先（null なら保存しない）。</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? FilePath { get; set; }

        public static string DefaultPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoGame", "map_learning.json");

        /// <summary>path から読む。無い・壊れているときは空で始める。</summary>
        public static MapLearning Load(string? path)
        {
            MapLearning learning = new();
            if (path is not null && File.Exists(path))
            {
                try
                {
                    learning = JsonSerializer.Deserialize<MapLearning>(File.ReadAllText(path)) ?? new MapLearning();
                }
                catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
                {
                    learning = new MapLearning();
                }
            }

            learning.FilePath = path;
            return learning;
        }

        public void Save()
        {
            if (FilePath is null)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 保存できなくても動きには関係しない。
            }
        }

        /// <summary>縮尺（ReferenceScale などの設定値）ごとの記録の鍵。</summary>
        public static string MotionKey(double configuredScale) => configuredScale.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);

        public LearnedMotion? FindMotion(double configuredScale) =>
            Motion.TryGetValue(MotionKey(configuredScale), out LearnedMotion? motion) ? motion : null;

        public LearnedMotion GetMotion(double configuredScale)
        {
            string key = MotionKey(configuredScale);
            if (!Motion.TryGetValue(key, out LearnedMotion? motion))
            {
                motion = new LearnedMotion();
                Motion[key] = motion;
            }

            return motion;
        }

        public bool TryGetPlace(string name, out Point2d position)
        {
            if (Places.TryGetValue(MapReference.NormalizeLabel(name), out LearnedPlace? place))
            {
                position = new Point2d(place.X, place.Y);
                return true;
            }

            position = default;
            return false;
        }

        /// <summary>名前を確かめた地点を覚える。何度も確かめた所は位置を平均する。</summary>
        public void RememberPlace(string name, Point2d position)
        {
            string key = MapReference.NormalizeLabel(name);
            if (key.Length == 0)
            {
                return;
            }

            if (Places.TryGetValue(key, out LearnedPlace? place) && Math.Abs(place.X - position.X) + Math.Abs(place.Y - position.Y) < 20)
            {
                int n = Math.Min(place.Count, 9);
                place.X = (place.X * n + position.X) / (n + 1);
                place.Y = (place.Y * n + position.Y) / (n + 1);
                place.Count++;
                place.LastSeen = DateTime.Now;
            }
            else
            {
                Places[key] = new LearnedPlace { X = position.X, Y = position.Y, Count = 1 };
            }
        }

        /// <summary>前の値と新しい値をなじませる（初めてなら新しい値）。</summary>
        public static double Blend(double previous, double observed, double weight = 0.3) =>
            previous > 0 ? previous * (1 - weight) + observed * weight : observed;
    }
}
