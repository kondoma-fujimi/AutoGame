using AutoGameApprication.Controller;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace VisionCheck;

/// <summary>
/// マップ移動（地図作り・カーソル合わせ）のシミュレーション。
/// 作り物の大きなマップにサンプル画像から切り出したそらをとぶアイコンを置き、
/// SV のマップ画面のように「カーソルは画面中央、スティックでマップが動く」画面を作って MapNavigator を動かす。
/// 時間は仮想時計で進めるので、すぐに終わる。
/// </summary>
internal sealed class MapSimulation : IMapController, IDisposable
{
    private const int MapLeft = 164;
    private const int MapTop = 136;
    private const int MapRight = 1116;
    private const int MapBottom = 600;

    private readonly Random _random;
    private Mat _world;
    private List<(Mat World, double Scale, List<(Point2d Position, string Kind)> Icons)>? _levels;
    private int _level;
    private readonly Mat _baseFrame;
    private readonly int _cursorX = 640;
    private readonly int _cursorY = 360;
    private readonly double _speed;
    private byte _stickX = 0x80;
    private byte _stickY = 0x80;
    private double _heldMilliseconds;

    public MapSimulation(string samplesDirectory, int seed, double speed)
        : this(samplesDirectory, seed, speed, null, null)
    {
    }

    /// <summary>
    /// world を渡すと、それをマップの絵として使い、icons の位置にアイコンを貼る（地図画像を拡大したものなど）。
    /// 渡さなければ作り物のマップを作って、アイコンをばらまく。
    /// </summary>
    public MapSimulation(string samplesDirectory, int seed, double speed, Mat? world, IReadOnlyList<(Point2d Position, string Kind)>? icons)
    {
        _random = new Random(seed);
        _speed = speed;
        using Mat sample = Cv2.ImRead(Path.Combine(samplesDirectory, "sv_map_bake1.jpg"), ImreadModes.Color);
        _baseFrame = new Mat();
        Cv2.Resize(sample, _baseFrame, new Size(1280, 720));

        using Mat pokecenter = new Mat(_baseFrame, new Rect(1074 - 20, 174 - 20, 40, 40)).Clone();
        using Mat fly = new Mat(_baseFrame, new Rect(1023 - 18, 332 - 21, 36, 42)).Clone();
        using Mat decoy = new Mat(_baseFrame, new Rect(795 - 20, 237 - 20, 40, 40)).Clone();

        _pokecenterIcon = pokecenter.Clone();
        _flyIcon = fly.Clone();
        if (world is not null && icons is not null)
        {
            _world = world;
            Icons = icons.ToList();
            foreach ((Point2d position, string kind) in Icons)
            {
                Paste(_world, kind == "pokecenter" ? pokecenter : fly, position);
            }

            return;
        }

        _world = CreateWorld(3200, 2200);
        Icons = new List<(Point2d Position, string Kind)>();
        for (int attempt = 0; attempt < 5000 && Icons.Count < 22; attempt++)
        {
            var position = new Point2d(_random.Next(80, _world.Width - 80), _random.Next(80, _world.Height - 80));
            if (Icons.All(icon => MapVision.Distance(icon.Position, position) > 140))
            {
                Icons.Add((position, Icons.Count % 2 == 0 ? "pokecenter" : "fly"));
            }
        }

        var decoys = new List<Point2d>();
        for (int attempt = 0; attempt < 5000 && decoys.Count < 15; attempt++)
        {
            var position = new Point2d(_random.Next(60, _world.Width - 60), _random.Next(60, _world.Height - 60));
            if (Icons.All(icon => MapVision.Distance(icon.Position, position) > 80) && decoys.All(other => MapVision.Distance(other, position) > 80))
            {
                decoys.Add(position);
            }
        }

        foreach ((Point2d position, string kind) in Icons)
        {
            Paste(_world, kind == "pokecenter" ? pokecenter : fly, position);
        }

        foreach (Point2d position in decoys)
        {
            Paste(_world, decoy, position);
        }
    }

    /// <summary>本当のアイコンの位置（マップの絵の座標）。</summary>
    public List<(Point2d Position, string Kind)> Icons { get; private set; }

    /// <summary>全体図（島全体を真ん中に表示し、プレイヤーのアイコンを描く）の縮尺の番号。無ければ -1。</summary>
    public int OverviewLevel { get; set; } = -1;

    /// <summary>全体図に描くプレイヤーのアイコンと、プレイヤーの位置（倍率 1 の座標）。</summary>
    public Mat? PlayerIcon { get; set; }
    public Point2d? PlayerPosition { get; set; }

    /// <summary>カーソルの絵（cursol.png を 1.3 倍）と、描く所の形。あれば丸の代わりに描き、全体図にも（色の弧なしで）描く。</summary>
    public Mat? CursorIcon { get; set; }
    public Mat? CursorMask { get; set; }
    public Mat? CursorInnerMask { get; set; }

    /// <summary>今の縮尺の倍率（SetZoomLevels で縮尺を作ったときだけ意味がある）。</summary>
    public double CurrentScale => _levels is null ? 1 : _levels[_level].Scale;

    private Mat? _pokecenterIcon;
    private Mat? _flyIcon;

    /// <summary>
    /// ZL / ZR で切り替わる縮尺を作る。levels は小さい倍率から順に。今のマップの絵（コンストラクタで渡した world）と同じものは
    /// そのまま使い、ほかの縮尺の絵にはアイコンを貼る。ZR で 1 段拡大、ZL で 1 段縮小し、カーソルの指す場所は変わらない。
    /// </summary>
    public void SetZoomLevels(List<(Mat World, double Scale, List<(Point2d Position, string Kind)> Icons)> levels, int current)
    {
        foreach ((Mat world, _, List<(Point2d Position, string Kind)> icons) in levels)
        {
            if (ReferenceEquals(world, _world))
            {
                continue;
            }

            foreach ((Point2d position, string kind) in icons)
            {
                Paste(world, kind == "pokecenter" ? _pokecenterIcon! : _flyIcon!, position);
            }
        }

        _levels = levels;
        _level = current;
        _world = levels[current].World;
        Icons = levels[current].Icons;
    }

    /// <summary>カーソルが指しているマップの絵の座標。</summary>
    public Point2d CursorWorld { get; set; }

    public long VirtualMilliseconds { get; private set; }

    public Point2d ScreenToWorld(Point2d screen) => new(screen.X - _cursorX + CursorWorld.X, screen.Y - _cursorY + CursorWorld.Y);

    private Mat CreateWorld(int width, int height)
    {
        // 色のむら（大きな模様）＋ 等高線 ＋ 道 ＋ 小さな点で、マップらしい模様を作る。
        using var low = new Mat(height / 80, width / 80, MatType.CV_32FC3);
        Cv2.Randu(low, Scalar.All(0), Scalar.All(1));
        using var field = new Mat();
        Cv2.Resize(low, field, new Size(width, height), 0, 0, InterpolationFlags.Cubic);
        var world = new Mat();
        field.ConvertTo(world, MatType.CV_8UC3, 120, 70);

        using var gray = new Mat();
        Cv2.CvtColor(world, gray, ColorConversionCodes.BGR2GRAY);
        using var edges = new Mat();
        using var bands = new Mat();
        gray.ConvertTo(bands, MatType.CV_8U, 1, 0);
        Cv2.Threshold(bands, bands, 130, 255, ThresholdTypes.Binary);
        Cv2.Canny(bands, edges, 50, 150);
        world.SetTo(new Scalar(60, 120, 170), edges);

        for (int i = 0; i < 160; i++)
        {
            var a = new Point(_random.Next(width), _random.Next(height));
            var b = new Point(a.X + _random.Next(-300, 300), a.Y + _random.Next(-300, 300));
            Cv2.Line(world, a, b, new Scalar(200, 220, 230), _random.Next(2, 5));
        }

        for (int i = 0; i < 1500; i++)
        {
            Cv2.Circle(world, new Point(_random.Next(width), _random.Next(height)), _random.Next(2, 6),
                new Scalar(_random.Next(40, 200), _random.Next(80, 200), _random.Next(40, 120)), -1);
        }

        // 右下の一部は模様の少ない海にする（動いた量を測りにくい場所）。SV の海もうっすら模様がある。
        var sea = new Rect(width * 2 / 3, height * 2 / 3, width / 3, height / 3);
        using (var waves = new Mat(sea.Height / 20, sea.Width / 20, MatType.CV_32FC3))
        using (var wavesBig = new Mat())
        {
            Cv2.Randu(waves, Scalar.All(0), Scalar.All(1));
            Cv2.Resize(waves, wavesBig, sea.Size, 0, 0, InterpolationFlags.Cubic);
            using var seaImage = new Mat();
            wavesBig.ConvertTo(seaImage, MatType.CV_8UC3, 14, 135);
            seaImage.CopyTo(world[sea]);
        }

        for (int x = sea.X; x < sea.Right; x += 160)
        {
            Cv2.Line(world, new Point(x, sea.Y), new Point(x, sea.Bottom), new Scalar(160, 150, 80), 1);
        }

        return world;
    }

    private static void Paste(Mat target, Mat image, Point2d center)
    {
        var rect = new Rect((int)center.X - image.Width / 2, (int)center.Y - image.Height / 2, image.Width, image.Height);
        Rect inside = rect.Intersect(new Rect(0, 0, target.Width, target.Height));
        if (inside.Width <= 0 || inside.Height <= 0)
        {
            return;
        }

        using var part = new Mat(image, new Rect(inside.X - rect.X, inside.Y - rect.Y, inside.Width, inside.Height));
        part.CopyTo(target[inside]);
    }

    public Mat Render()
    {
        Mat frame = _baseFrame.Clone();
        var panel = new Rect(MapLeft, MapTop, MapRight - MapLeft, MapBottom - MapTop);
        using var view = new Mat(panel.Size, MatType.CV_8UC3, new Scalar(68, 42, 31));
        bool overview = _levels is not null && _level == OverviewLevel;
        int worldX = (int)Math.Round(CursorWorld.X) - (_cursorX - MapLeft);
        int worldY = (int)Math.Round(CursorWorld.Y) - (_cursorY - MapTop);
        if (overview)
        {
            // 全体図は島全体を真ん中に表示する（カーソルの位置に関係なく動かない）。
            worldX = -(panel.Width - _world.Width) / 2;
            worldY = -(panel.Height - _world.Height) / 2;
        }
        Rect source = new Rect(worldX, worldY, panel.Width, panel.Height).Intersect(new Rect(0, 0, _world.Width, _world.Height));
        if (source.Width > 0 && source.Height > 0)
        {
            source.CopyToTarget(_world, view, worldX, worldY);
        }

        view.CopyTo(frame[panel]);
        // 左のボタン列と縮尺表示はマップと一緒に動かない。
        foreach (Rect fixedRect in new[] { new Rect(164, 136, 94, 464), new Rect(164, 136, 186, 44) })
        {
            _baseFrame[fixedRect].CopyTo(frame[fixedRect]);
        }

        if (overview)
        {
            if (PlayerIcon is not null && PlayerPosition is Point2d player)
            {
                var at = new Point2d(MapLeft - worldX + player.X * CurrentScale, MapTop - worldY + player.Y * CurrentScale);
                Paste(frame, PlayerIcon, at);
            }

            if (CursorIcon is not null && CursorInnerMask is not null)
            {
                PasteMasked(frame, CursorIcon, CursorInnerMask, new Point2d(MapLeft - worldX + CursorWorld.X, MapTop - worldY + CursorWorld.Y));
            }

            using var overviewNoise = new Mat(frame.Size(), MatType.CV_8UC3);
            Cv2.Randn(overviewNoise, Scalar.All(0), Scalar.All(2));
            Cv2.Add(frame, overviewNoise, frame);
            return frame;
        }

        // カーソル。
        if (CursorIcon is not null && CursorMask is not null)
        {
            PasteMasked(frame, CursorIcon, CursorMask, new Point2d(_cursorX, _cursorY - 2));
        }
        else
        {
            Cv2.Circle(frame, new Point(_cursorX, _cursorY), 30, new Scalar(80, 60, 170), 6);
            Cv2.Circle(frame, new Point(_cursorX - 9, _cursorY - 38), 7, new Scalar(230, 200, 60), 3);
            Cv2.Circle(frame, new Point(_cursorX + 9, _cursorY - 38), 7, new Scalar(230, 200, 60), 3);
        }
        int near = Icons.FindIndex(icon => MapVision.Distance(icon.Position, CursorWorld) <= 12);
        if (near >= 0)
        {
            // 地名の札（場所ごとに違う模様）。
            var label = new Rect(_cursorX - 105, _cursorY - 130, 210, 40);
            frame[label].SetTo(new Scalar(245, 245, 245));
            var labelRandom = new Random(near);
            for (int i = 0; i < 6; i++)
            {
                Cv2.Rectangle(frame, new Rect(label.X + 20 + i * 28, label.Y + 10, 20, 20),
                    new Scalar(labelRandom.Next(30, 90), labelRandom.Next(30, 90), labelRandom.Next(30, 90)), -1);
            }
        }

        using var noise = new Mat(frame.Size(), MatType.CV_8UC3);
        Cv2.Randn(noise, Scalar.All(0), Scalar.All(2));
        Cv2.Add(frame, noise, frame);
        return frame;
    }

    private static void PasteMasked(Mat frame, Mat image, Mat mask, Point2d center)
    {
        var rect = new Rect((int)Math.Round(center.X - image.Width / 2.0), (int)Math.Round(center.Y - image.Height / 2.0), image.Width, image.Height);
        Rect clipped = rect.Intersect(new Rect(0, 0, frame.Width, frame.Height));
        if (clipped.Width <= 0 || clipped.Height <= 0)
        {
            return;
        }

        var local = new Rect(clipped.X - rect.X, clipped.Y - rect.Y, clipped.Width, clipped.Height);
        using var target = new Mat(frame, clipped);
        using var source = new Mat(image, local);
        using var sourceMask = new Mat(mask, local);
        source.CopyTo(target, sourceMask);
    }

    // ---- IMapController ----

    /// <summary>スティックを倒してからマップが動き始めるまでの遅れ（ms、コントローラー → ゲーム → キャプチャ）。</summary>
    public int InputLagMilliseconds { get; set; }

    /// <summary>スティックを離した後、マップが滑り続ける時間（ms、だんだん遅くなる）。</summary>
    public int SlideMilliseconds { get; set; }

    /// <summary>1 枚取るのにかかる時間（ms、キャプチャの 1 コマ）。</summary>
    public int CaptureMilliseconds { get; set; }

    // 入力の履歴（遅れを作るため）。
    private readonly List<(long Time, byte X, byte Y)> _inputs = new() { (0, 0x80, 0x80) };
    private byte _effectiveX = 0x80;
    private byte _effectiveY = 0x80;
    private Point2d _lastVelocity;
    private double _slideElapsed = double.MaxValue;

    public void SetLeftStick(byte x, byte y)
    {
        _stickX = x;
        _stickY = y;
        _inputs.Add((VirtualMilliseconds, x, y));
    }

    public void Release() => SetLeftStick(0x80, 0x80);

    public long NowMilliseconds => VirtualMilliseconds;

    public void Wait(int milliseconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Advance(milliseconds);
    }

    private void Advance(int milliseconds)
    {
        for (int t = 0; t < milliseconds; t += 5)
        {
            VirtualMilliseconds += Math.Min(5, milliseconds - t);
            // 遅れの分だけ前の入力が今効いている。
            long effectiveTime = VirtualMilliseconds - InputLagMilliseconds;
            (long _, byte ex, byte ey) = _inputs.LastOrDefault(input => input.Time <= effectiveTime, (0, _effectiveX, _effectiveY));
            if (ex != _effectiveX || ey != _effectiveY)
            {
                _heldMilliseconds = 0;
                _effectiveX = ex;
                _effectiveY = ey;
            }

            double vx = (_effectiveX - 128) / 127.0;
            double vy = (_effectiveY - 128) / 127.0;
            Point2d velocity;
            if (vx != 0 || vy != 0)
            {
                // 倒し始めは少し遅く、だんだん速くなる。速さは毎回少しぶれる。
                double ramp = Math.Min(1.0, 0.5 + _heldMilliseconds / 600.0);
                double jitter = 1 + (_random.NextDouble() - 0.5) * 0.06;
                velocity = new Point2d(vx, vy) * (_speed * ramp * jitter);
                _lastVelocity = velocity;
                _slideElapsed = 0;
                _heldMilliseconds += 5;
            }
            else if (_slideElapsed < SlideMilliseconds)
            {
                // 離した後も少し滑る。
                velocity = _lastVelocity * (1 - _slideElapsed / SlideMilliseconds);
                _slideElapsed += 5;
            }
            else
            {
                continue;
            }

            double x = Math.Clamp(CursorWorld.X + velocity.X * 5, 0, _world.Width - 1);
            double y = Math.Clamp(CursorWorld.Y + velocity.Y * 5, 0, _world.Height - 1);
            CursorWorld = new Point2d(x, y);
        }

        if (_inputs.Count > 64)
        {
            _inputs.RemoveRange(0, _inputs.Count - 32);
        }
    }

    private int _captures;

    public Mat CaptureFrame(CancellationToken cancellationToken)
    {
        Advance(CaptureMilliseconds);
        // 部分行列（frame[rect]）の後始末はファイナライザー頼みなので、ときどき GC を回して画素のメモリを返す。
        if (++_captures % 64 == 0)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return Render();
    }

    public void Press(SwitchButton button, int pressMilliseconds, int waitAfterMilliseconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VirtualMilliseconds += pressMilliseconds + waitAfterMilliseconds;
        if (_levels is null)
        {
            return;
        }

        int next = button switch
        {
            SwitchButton.ZR => Math.Min(_level + 1, _levels.Count - 1),
            SwitchButton.ZL => Math.Max(_level - 1, 0),
            _ => _level
        };
        if (next == _level)
        {
            return;
        }

        // カーソルの指す場所を中心に拡大・縮小する。
        double ratio = _levels[next].Scale / _levels[_level].Scale;
        CursorWorld = new Point2d(CursorWorld.X * ratio, CursorWorld.Y * ratio);
        _level = next;
        _world = _levels[next].World;
        Icons = _levels[next].Icons;
    }

    public void Dispose()
    {
        if (_levels is not null)
        {
            foreach ((Mat world, _, _) in _levels)
            {
                world.Dispose();
            }
        }

        _pokecenterIcon?.Dispose();
        _flyIcon?.Dispose();
        _world.Dispose();
        _baseFrame.Dispose();
    }
}

internal static class RectCopyExtensions
{
    /// <summary>world の source 部分を、view の (source - (worldX, worldY)) の位置へ写す。</summary>
    public static void CopyToTarget(this Rect source, Mat world, Mat view, int worldX, int worldY)
    {
        var target = new Rect(source.X - worldX, source.Y - worldY, source.Width, source.Height);
        world[source].CopyTo(view[target]);
    }
}

internal static class MapSimulationRunner
{
    public static int Run(string samplesDirectory, string templatesDirectory, int seed, double speed)
    {
        var options = new MapNavigationOptions();
        List<MapIconTemplate> icons = MapIconTemplate.LoadFrom(Path.Combine(templatesDirectory, MapIconTemplate.DirectoryName));
        Console.WriteLine($"アイコン見本 {icons.Count} 個: {string.Join(", ", icons.Select(icon => $"{icon.Name} {icon.Image.Width}x{icon.Image.Height}"))}");
        using var sim = new MapSimulation(samplesDirectory, seed, speed);
        Console.WriteLine("本当のアイコン: " + string.Join(" ", sim.Icons.Select(i => $"({i.Position.X:F0},{i.Position.Y:F0})")));
        Console.WriteLine($"シミュレーション: seed={seed}, 速さ {speed:F2}px/ms, 本当のアイコン {sim.Icons.Count} 個");
        int failures = 0;

        // 1. 地図を作る
        sim.CursorWorld = new Point2d(1500, 1100);
        var navigator = new MapNavigator(sim, options, icons, message => Console.WriteLine($"  [scan] {message}"));
        MapAtlas atlas = navigator.Scan("ZL*4, ZR", CancellationToken.None);
        Console.WriteLine($"地図作り: {sim.VirtualMilliseconds / 1000.0:F0} 秒（仮想時間）, {atlas}");

        // 地図座標とマップの絵の座標のずれ（走査の始まりの位置で決まる）を、近いもの同士の中央値で求める。
        (double offsetX, double offsetY) = FindOffset(atlas, sim);
        int matched = 0;
        double maxError = 0;
        var errors = new List<double>();
        foreach ((Point2d position, string kind) in sim.Icons)
        {
            MapIcon? nearest = atlas.NearestIcon(position.X - offsetX, position.Y - offsetY, 20);
            if (nearest is null)
            {
                Console.WriteLine($"  見落とし: ({position.X:F0}, {position.Y:F0}) {kind}");
                continue;
            }

            matched++;
            double error = nearest.DistanceTo(position.X - offsetX, position.Y - offsetY);
            errors.Add(error);
            maxError = Math.Max(maxError, error);
        }

        int falsePositives = atlas.Icons.Count(icon =>
            sim.Icons.All(truth => MapVision.Distance(truth.Position, new Point2d(icon.X + offsetX, icon.Y + offsetY)) > 20));
        foreach (MapIcon icon in atlas.Icons.Where(icon =>
                     sim.Icons.All(truth => MapVision.Distance(truth.Position, new Point2d(icon.X + offsetX, icon.Y + offsetY)) > 20)))
        {
            Console.WriteLine($"  誤検出: #{icon.Id} 絵の座標 ({icon.X + offsetX:F0}, {icon.Y + offsetY:F0}) {icon.Kind} {icon.Score:F2} {icon.Seen}回");
        }

        Console.WriteLine($"アイコン: 見つけた {matched}/{sim.Icons.Count}, 誤検出 {falsePositives}, 位置のずれ 平均 {errors.DefaultIfEmpty().Average():F1}px 最大 {maxError:F1}px");
        if (matched < sim.Icons.Count || falsePositives > 0 || maxError > 12)
        {
            failures++;
        }

        // 2. 目的地を登録して、離れた場所から合わせる
        var targets = sim.Icons.Where((_, index) => index % 4 == 1).Take(5).ToList();
        int navigationOk = 0;
        foreach ((Point2d position, string kind) in targets)
        {
            sim.CursorWorld = position;
            using Mat frame = sim.Render();
            using Mat gray = NavigationImages.ToBaseGray(frame);
            using Mat template = NavigationImages.CropAround(gray, options.CursorX, options.CursorY, options.TemplateSize);
            var destination = new MapDestination { Name = $"({position.X:F0},{position.Y:F0})", TemplatePng = NavigationImages.EncodePng(template) };
            var located = MapNavigator.LocateCursor(frame, atlas, options);
            if (located?.Icon is MapIcon icon)
            {
                MapNavigator.SetMapPosition(destination, atlas, new Point2d(icon.X, icon.Y), icon);
            }

            var linkCheck = new MapDestination { TemplatePng = destination.TemplatePng };
            bool linked = MapNavigator.LinkDestination(linkCheck, atlas, options);
            bool linkSame = linked && linkCheck.IconId == destination.IconId;

            sim.CursorWorld = new Point2d(sim.Icons[(targets.IndexOf((position, kind)) * 7 + 3) % sim.Icons.Count].Position.X + 37,
                sim.Icons[(targets.IndexOf((position, kind)) * 7 + 3) % sim.Icons.Count].Position.Y - 51);
            long start = sim.VirtualMilliseconds;
            string result;
            try
            {
                var nav = new MapNavigator(sim, options, icons, message => Console.WriteLine($"    {message}"));
                nav.AlignToDestination(destination, template, atlas, CancellationToken.None);
                double error = MapVision.Distance(sim.CursorWorld, position);
                result = error <= options.Tolerance + 2 ? $"OK（ずれ {error:F1}px）" : $"NG（別の場所 ずれ {error:F0}px）";
                if (error <= options.Tolerance + 2)
                {
                    navigationOk++;
                }
            }
            catch (NavigationException exception)
            {
                result = $"NG（{exception.Message}）";
            }

            Console.WriteLine($"  目的地 {destination.Name} {kind}: 登録時の紐付け {(destination.IconId is int id ? $"#{id}" : "なし")}, " +
                              $"画像からの紐付け {(linkSame ? "一致" : linked ? $"#{linkCheck.IconId}（違う）" : "失敗")}, " +
                              $"移動 {result}, {(sim.VirtualMilliseconds - start) / 1000.0:F1} 秒");
        }

        Console.WriteLine($"地図ありの移動: {navigationOk}/{targets.Count}");
        if (navigationOk < targets.Count)
        {
            failures++;
        }

        // 3. 地図なし（画面に見えるアイコンから探す）
        int withoutAtlasOk = 0;
        foreach ((Point2d position, _) in targets)
        {
            sim.CursorWorld = position;
            using Mat frame = sim.Render();
            using Mat gray = NavigationImages.ToBaseGray(frame);
            using Mat template = NavigationImages.CropAround(gray, options.CursorX, options.CursorY, options.TemplateSize);
            var destination = new MapDestination { Name = "地図なし", TemplatePng = NavigationImages.EncodePng(template) };
            sim.CursorWorld = new Point2d(position.X - 260, position.Y + 140);
            try
            {
                new MapNavigator(sim, options, icons, _ => { }).AlignToDestination(destination, template, null, CancellationToken.None);
                if (MapVision.Distance(sim.CursorWorld, position) <= options.Tolerance + 2)
                {
                    withoutAtlasOk++;
                }
            }
            catch (NavigationException exception)
            {
                Console.WriteLine($"  地図なし NG: {exception.Message}");
            }
        }

        Console.WriteLine($"地図なしの移動（目的地が画面内）: {withoutAtlasOk}/{targets.Count}");
        if (withoutAtlasOk < targets.Count)
        {
            failures++;
        }

        using Mat rendered = MapNavigator.RenderAtlas(atlas, Array.Empty<MapDestination>());
        string output = Path.Combine(Path.GetTempPath(), $"map_atlas_sim_{seed}.png");
        Cv2.ImWrite(output, rendered);
        Console.WriteLine($"地図の画像: {output}");
        Console.WriteLine(failures == 0 ? "結果: OK" : $"結果: NG（{failures} 項目）");
        return failures == 0 ? 0 : 3;
    }

    /// <summary>地図座標 → マップの絵の座標のずれ（走査の始まりで決まる）。最も多くのアイコンが重なるずれを選ぶ。</summary>
    private static (double X, double Y) FindOffset(MapAtlas atlas, MapSimulation sim)
    {
        (double X, double Y) best = (0, 0);
        int bestCount = -1;
        foreach (MapIcon icon in atlas.Icons)
        {
            foreach ((Point2d truth, _) in sim.Icons)
            {
                double dx = truth.X - icon.X;
                double dy = truth.Y - icon.Y;
                int count = atlas.Icons.Count(other =>
                    sim.Icons.Any(t => Math.Abs(t.Position.X - other.X - dx) <= 8 && Math.Abs(t.Position.Y - other.Y - dy) <= 8));
                if (count > bestCount)
                {
                    bestCount = count;
                    best = (dx, dy);
                }
            }
        }

        return best;
    }
}
