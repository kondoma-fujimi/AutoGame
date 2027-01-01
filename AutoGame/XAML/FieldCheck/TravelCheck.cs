using System.Diagnostics;
using System.Globalization;
using AutoGameApprication.Controller;
using AutoGameApprication.FieldSearch;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace FieldCheck;

/// <summary>テラスタルへの移動（結晶の印・旗・動いた量・向かい方）の確認。</summary>
internal static class TravelCheck
{
    /// <summary>マップ画面の画像で、結晶の印と旗を探して書き込んだ画像を残す。</summary>
    public static int Map(string iconDirectory, string[] files, string output)
    {
        List<MapIconTemplate> icons = MapIconTemplate.LoadFrom(iconDirectory, allLockIcons: true);
        var area = new Rect(264, 180, 852, 420);
        foreach (string path in files)
        {
            using Mat image = Cv2.ImRead(path);
            using Mat screen = MapVision.ToBaseBgr(image);
            var clock = Stopwatch.StartNew();
            List<DetectedIcon> found = MapTerastal.Detect(screen, icons, area);
            long milliseconds = clock.ElapsedMilliseconds;
            Point2d? flag = MapTerastal.FindFlag(screen, area);
            Console.WriteLine($"{Path.GetFileName(path)}: 結晶 {found.Count} 個（{milliseconds} ミリ秒）{string.Join("、", found.Select(icon => $"{MapTerastal.NameOf(icon.Kind)} {icon.Score:F2}"))} 旗 {(flag is { } at ? $"({at.X:F0}, {at.Y:F0})" : "なし")} 旗の下 {(MapTerastal.FindFlagged(screen, icons, area) is { } under ? $"{MapTerastal.NameOf(under.Kind)} {under.Score:F2}" : "なし")}");
            foreach (DetectedIcon icon in found)
            {
                Cv2.Circle(screen, icon.Center.ToPoint(), 24, new Scalar(0, 0, 255), 2);
            }

            Cv2.ImWrite(Path.Combine(output, "map_" + Path.GetFileNameWithoutExtension(path) + ".jpg"), screen);
        }

        return 0;
    }

    /// <summary>フィールドの画像で、動いた量の積み上げを地図で読んだ場所と比べ、旗の見まちがいを数える。</summary>
    public static int Odometer(string mapPath, string[] files)
    {
        using var locator = new MinimapLocator(mapPath);
        using var odometer = new MinimapOdometer();
        MapPosition? from = null;
        Point2d sum = default;
        var errors = new List<double>();
        int field = 0, unknown = 0, flags = 0, steps = 0;
        double path = 0, travelled = 0;
        MapPosition? last = null;
        long spent = 0;
        foreach (string file in files)
        {
            using Mat image = Cv2.ImRead(file);
            using Mat screen = MapVision.ToBaseBgr(image);
            if (!FieldScreen.IsBrightField(screen) || MinimapView.ReadNorth(screen) is not { } north)
            {
                odometer.Reset();
                from = last = null;
                continue;
            }

            field++;
            if (MinimapView.FindFlag(screen, north) is not null)
            {
                flags++;
                Console.WriteLine($"旗の見まちがい: {Path.GetFileName(file)}");
            }

            long start = Stopwatch.GetTimestamp();
            Point2d? moved = odometer.Update(screen, north);
            spent += Stopwatch.GetTimestamp() - start;
            if (moved is not { } step)
            {
                unknown++;
                from = last = null;
                continue;
            }

            sum += step;
            if (locator.Locate(screen) is not { } here)
            {
                continue;
            }

            if (from is not { } origin)
            {
                from = here;
                sum = default;
                travelled = 0;
            }
            else
            {
                travelled += last is { } before ? here.DistanceTo(before.X, before.Y) : 0;
                if (++steps % 25 == 0)
                {
                    errors.Add(here.DistanceTo(origin.X + sum.X, origin.Y + sum.Y));
                    path += travelled;
                    from = here;
                    sum = default;
                    travelled = 0;
                }
            }

            last = here;
        }

        errors.Sort();
        Console.WriteLine($"フィールド {field} 枚、測れない {unknown} 枚、旗の見まちがい {flags} 枚、1 枚 {spent * 1000.0 / Stopwatch.Frequency / Math.Max(1, field):F1} ミリ秒");
        if (errors.Count > 0)
        {
            Console.WriteLine($"25 枚ごとのずれ（{errors.Count} 回、平均で {path / errors.Count:F1}px 動く間）: 真ん中 {errors[errors.Count / 2]:F2}px、90% {errors[errors.Count * 9 / 10]:F2}px、最大 {errors[^1]:F2}px");
        }

        return 0;
    }

    /// <summary>フィールドの画像で、ミニマップの旗と結晶の印がどこに見えるかを並べる。</summary>
    public static int Minimap(string iconDirectory, string type, string[] files)
    {
        List<MapIconTemplate> icons = MapIconTemplate.LoadFrom(iconDirectory, allLockIcons: true).Where(icon => icon.Name == "terastal_" + type).ToList();
        int flags = 0, crystals = 0, field = 0;
        foreach (string file in files)
        {
            using Mat image = Cv2.ImRead(file);
            using Mat screen = MapVision.ToBaseBgr(image);
            if (MinimapView.ReadNorth(screen) is not { } north || !FieldScreen.HasBrightMarker(screen))
            {
                continue;
            }

            field++;
            var clock = Stopwatch.StartNew();
            Point2d? flag = MinimapView.FindFlag(screen, 0);
            List<Point2d> found = MinimapView.FindCrystals(screen, 0, icons);
            flags += flag is null ? 0 : 1;
            crystals += found.Count > 0 ? 1 : 0;
            Console.WriteLine($"{Path.GetFileName(file)}: 旗 {(flag is { } at ? $"({at.X:F0}, {at.Y:F0}) 長さ {MinimapView.Length(at):F0}" : "なし")} 結晶 {string.Join(" ", found.Select(c => $"({c.X:F0}, {c.Y:F0})"))} 輪 {FlightRing.Measure(screen):F1}{(FieldScreen.IsMessage(screen) ? " 窓" : "")} 赤さ {RideKeeper.Measure(screen):F1} {clock.ElapsedMilliseconds}ms");
        }

        Console.WriteLine($"フィールド {field} 枚、旗 {flags} 枚、結晶 {crystals} 枚");
        return 0;
    }

    /// <summary>作り物のフィールドで、目的地まで着けるかをくり返し確かめる。</summary>
    public static int Travel(string mapPath, int count, bool showFlag, bool walls, TravelStyle style, string flight, bool drop)
    {
        using Mat small = Cv2.ImRead(mapPath);
        using var world = new Mat();
        // 地図画像の 1px は、マップの 2 番目の縮尺で 2.2px。
        Cv2.Resize(small, world, new Size(), 2.2 * MinimapView.PixelsPerMapPixel, 2.2 * MinimapView.PixelsPerMapPixel, InterpolationFlags.Cubic);
        int arrived = 0;
        Parallel.For(1, count + 1, new ParallelOptions { MaxDegreeOfParallelism = 4 }, seed =>
        {
            var random = new Random(seed);
            using var field = new SimulatedField(world, random, showFlag, walls, flight, drop);
            var messages = new List<string>();
            var traveler = new FieldTraveler(field, messages.Add) { Style = style, Crystals = showFlag ? field.Crystals : null, Remeasure = _ => field.ToTarget * (1 + random.NextDouble() * 0.02) };
            string result;
            try
            {
                traveler.Travel(field.ToTarget, CancellationToken.None);
                result = MinimapView.Length(field.ToTarget) <= 8 ? "着いた" : "着いていないのに止まった";
                if (result == "着いた")
                {
                    Interlocked.Increment(ref arrived);
                }
            }
            catch (NavigationException exception)
            {
                result = exception.Message;
            }

            lock (small)
            {
                Console.WriteLine($"{seed}: 距離 {field.StartDistance:F0} → 残り {MinimapView.Length(field.ToTarget):F1}、{field.NowMilliseconds / 1000.0:F0} 秒、壁に当たった {field.Blocked / 1000.0:F0} 秒、地上 {field.OnGround / 1000.0:F0} 秒、乗っている={field.Riding}、歩いた {field.OnFoot / 1000.0:F0} 秒、{result}");
                if (result != "着いた" || Environment.GetEnvironmentVariable("TRAVEL_LOG") is not null)
                {
                    messages.ForEach(message => Console.WriteLine("   " + message));
                }
            }
        });

        Console.WriteLine($"着いた {arrived}/{count}");
        return arrived == count ? 0 : 1;
    }

    /// <summary>ミニマップだけを描く作り物のフィールド。時間は仮想時計で進める。速さなどは見込みの値。</summary>
    private sealed class SimulatedField : IFieldPad, IDisposable
    {
        private readonly Mat _world;
        private readonly bool _showFlag;
        private readonly List<(Point2d From, Point2d To)> _walls = new();
        private readonly Point2d _target;
        private Point2d _at;
        private double _heading;
        private ushort _buttons;
        private double _leftX, _leftY, _rightX;
        private readonly string _flight;
        private readonly bool _drop;
        private readonly Random _random;
        private bool _dashing;
        private bool _flying;
        private bool _gliding;
        private double _height;
        private double _rise;
        private long _ringUntil;
        private bool _arrived;

        public SimulatedField(Mat world, Random random, bool showFlag, bool walls, string flight, bool drop)
        {
            _flight = flight;
            _drop = drop;
            _random = new Random(random.Next());
            _dropAt = 12000;
            _world = world;
            _showFlag = showFlag;
            do
            {
                _at = new Point2d(random.Next(400, world.Width - 400), random.Next(400, world.Height - 400));
                double angle = random.NextDouble() * Math.PI * 2, length = random.Next(120, 400);
                _target = new Point2d(_at.X + Math.Cos(angle) * length, _at.Y + Math.Sin(angle) * length);
            }
            while (!IsLand(_at) || !IsLand(_target) || !new Rect(200, 200, world.Width - 400, world.Height - 400).Contains(_target.ToPoint()));
            _heading = random.NextDouble() * 360;
            Riding = random.Next(4) == 0;
            StartDistance = MinimapView.Length(ToTarget);
            if (walls)
            {
                // 目的地へのまっすぐな道をふさぐ崖。
                Point2d way = ToTarget * (1 / StartDistance), side = new(-way.Y, way.X);
                Point2d middle = _at + way * (StartDistance * (0.3 + random.NextDouble() * 0.4));
                _walls.Add((middle - side * random.Next(8, 30), middle + side * random.Next(8, 30)));
            }
        }

        private bool IsLand(Point2d at)
        {
            if (!new Rect(0, 0, _world.Width, _world.Height).Contains(at.ToPoint()))
            {
                return false;
            }

            Vec3b color = _world.At<Vec3b>((int)at.Y, (int)at.X);
            return color.Item1 > color.Item0 + 25;
        }

        public Point2d ToTarget => _target - _at;
        public double StartDistance { get; }

        /// <summary>結晶の印。主人公の丸と重なるほど近いと見えない。</summary>
        public IReadOnlyList<Point2d> Crystals(Mat screen, double north) =>
            MinimapView.Length(ToTarget) is > 12 and < 80 ? new[] { ToTarget } : Array.Empty<Point2d>();

        public bool Riding { get; private set; }
        public double Blocked { get; private set; }

        /// <summary>地面にいた時間。ポケモンにぶつかるおそれがある。</summary>
        public double OnGround { get; private set; }

        /// <summary>乗らずにいた時間。</summary>
        public double OnFoot { get; private set; }

        private long _dropAt;
        public long NowMilliseconds { get; private set; }

        public void Send(ushort buttons, byte leftX, byte leftY, byte rightX)
        {
            ushort pressed = (ushort)(buttons & ~_buttons);
            _buttons = buttons;
            (_leftX, _leftY, _rightX) = ((leftX - 128) / 127.0, (leftY - 128) / 127.0, (rightX - 128) / 127.0);
            if ((pressed & SwitchButton.Plus.ToMask()) != 0)
            {
                Riding = !Riding;
                _dashing = false;
            }

            if (Riding && (pressed & SwitchButton.B.ToMask()) != 0)
            {
                // 飛行中と滑空中の B は落ちる。地面ではジャンプ、落ちている間は滑空。
                _gliding = !_flying && !_gliding && _height > 0;
                _rise = _height > 0 ? 0 : 9;
                _flying = false;
            }

            // 左スティックを前に倒していないと、飛行にならない。
            if (_gliding && _flight != "wrong" && _leftY < -0.5 && (pressed & SwitchButton.LeftStickClick.ToMask()) != 0)
            {
                _flying = true;
                _ringUntil = NowMilliseconds + 600;
                _gliding = false;
            }

            _dashing |= Riding && (pressed & SwitchButton.LeftStickClick.ToMask()) != 0;
        }

        public void Release()
        {
            Send(0, 0x80, 0x80, 0x80);
            _dashing = false;
        }

        public void Wait(int milliseconds, CancellationToken cancellationToken)
        {
            for (int t = 0; t < milliseconds; t += 10)
            {
                NowMilliseconds += 10;
                _heading += (_rightX + (_flying ? _leftX * 0.26 : 0)) * 95 * 0.01;
                OnGround += _height <= 0 ? 10 : 0;
                OnFoot += Riding ? 0 : 10;
                // 戦闘や落下の後のように、途中で歩きになる。段差は、乗っていてジャンプすれば登れる。
                if (_drop && NowMilliseconds >= _dropAt && _height <= 0)
                {
                    _dropAt = NowMilliseconds + 12000 + _random.Next(10000);
                    Riding = false;
                    _dashing = false;
                }

                _rise = _flying ? -_leftY * 8 : _gliding ? -1.5 : _rise - 0.25;
                _height = Math.Min(60, _height + _rise * 0.01);
                if (_height <= 0)
                {
                    _height = _rise = 0;
                    _flying = _gliding = false;
                }

                if (_flying)
                {
                    Point2d ahead = MinimapView.Turn(new Point2d(0, _leftY < -0.3 ? -0.085 : -0.125), _heading);
                    // 崖に当たると、はりついて飛行が終わる。
                    if (_height < 12 && _walls.Any(wall => Crosses(_at, _at + ahead, wall.From, wall.To)))
                    {
                        Blocked += 10;
                        _flying = false;
                        _height = 0;
                        continue;
                    }

                    _at += ahead;
                    continue;
                }

                double push = Math.Sqrt(_leftX * _leftX + _leftY * _leftY);
                if (push < 0.1)
                {
                    continue;
                }

                double speed = (Riding ? _dashing ? 16 : 10 : 5) * Math.Min(1, push);
                Point2d move = MinimapView.Turn(new Point2d(_leftX, _leftY) * (speed * 0.01 / push), _heading);
                if (!(_drop && Riding && _height > 1) && _walls.Any(wall => Crosses(_at, _at + move, wall.From, wall.To)))
                {
                    Blocked += 10;
                    continue;
                }

                _at += move;
            }
        }

        private static bool Crosses(Point2d a, Point2d b, Point2d c, Point2d d)
        {
            static double Side(Point2d p, Point2d q, Point2d r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
            return Side(a, b, c) * Side(a, b, d) < 0 && Side(c, d, a) * Side(c, d, b) < 0;
        }

        public Mat Capture(CancellationToken cancellationToken)
        {
            // 映像の遅れ。
            Wait(60, cancellationToken);
            var screen = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(70, 110, 80));
            const int half = 85;
            using var patch = new Mat();
            Cv2.GetRectSubPix(_world, new Size(half * 3 + 1, half * 3 + 1), new Point2f((float)_at.X, (float)_at.Y), patch);
            using Mat turn = Cv2.GetRotationMatrix2D(new Point2f(half * 1.5f, half * 1.5f), _heading, 1);
            using var turned = new Mat();
            Cv2.WarpAffine(patch, turned, turn, patch.Size());
            var center = new Point(MinimapView.CenterX, MinimapView.CenterY);
            using (var mask = new Mat(turned.Size(), MatType.CV_8UC1, Scalar.All(0)))
            {
                Cv2.Circle(mask, new Point(half * 3 / 2, half * 3 / 2), half, Scalar.All(255), -1);
                Rect place = new(center.X - half * 3 / 2, center.Y - half * 3 / 2, turned.Width, turned.Height);
                Rect inside = place & new Rect(0, 0, 1280, 720);
                var source = new Rect(inside.X - place.X, inside.Y - place.Y, inside.Width, inside.Height);
                using var from = new Mat(turned, source);
                using var part = new Mat(mask, source);
                using var to = new Mat(screen, inside);
                from.CopyTo(to, part);
            }

            // 主人公の体。コライドンに乗ると赤い所が大きい。
            Cv2.Rectangle(screen, Riding ? new Rect(590, 480, 100, 70) : new Rect(620, 500, 40, 35), new Scalar(40, 50, 190), -1);
            if (NowMilliseconds < _ringUntil)
            {
                Cv2.Circle(screen, 640, 340, 280, Scalar.All(255), 8);
            }

            double north = -_heading;
            Point2d up = MinimapView.Turn(new Point2d(0, -96), north);
            Cv2.Circle(screen, new Point(center.X + up.X, center.Y + up.Y), 13, new Scalar(122, 255, 60), -1);
            Cv2.Circle(screen, center, 8, new Scalar(20, 200, 235), -1);
            if (_showFlag)
            {
                Point2d flag = MinimapView.Turn(ToTarget, north);
                double length = MinimapView.Length(flag);
                // 実機と同じく、中では指す所の 28px 上、外ではふちに出て、着くと消える。
                flag = length < 80 ? new Point2d(flag.X, flag.Y - MinimapView.FlagAnchorY) : flag * (92 / length);
                _arrived |= length <= 20;
                if (!_arrived)
                {
                    DrawFlag(screen, new Point(center.X + flag.X, center.Y + flag.Y));
                }
            }

            using var minimap = new Mat(screen, new Rect(center.X - 120, center.Y - 120, 240, 240));
            using var noise = new Mat(minimap.Size(), MatType.CV_8UC3);
            Cv2.Randn(noise, Scalar.All(0), Scalar.All(2));
            Cv2.Add(minimap, noise, minimap);
            return screen;
        }

        private static void DrawFlag(Mat screen, Point at)
        {
            Point[] Hexagon(double radius) => Enumerable.Range(0, 6)
                .Select(i => new Point(at.X + radius * Math.Sin(i * Math.PI / 3), at.Y - radius * Math.Cos(i * Math.PI / 3))).ToArray();
            Cv2.FillConvexPoly(screen, Hexagon(15), new Scalar(75, 180, 220));
            Cv2.FillConvexPoly(screen, Hexagon(12), new Scalar(52, 84, 200));
            Cv2.Rectangle(screen, new Rect(at.X - 5, at.Y - 7, 3, 14), new Scalar(195, 215, 222), -1);
            Cv2.FillConvexPoly(screen, new[] { new Point(at.X - 3, at.Y - 7), new Point(at.X + 7, at.Y - 2), new Point(at.X - 3, at.Y + 3) }, new Scalar(195, 215, 222));
        }

        public void Dispose()
        {
        }
    }
}
