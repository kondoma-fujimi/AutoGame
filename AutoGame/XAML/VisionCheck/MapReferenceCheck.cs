using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace VisionCheck;

/// <summary>
/// 地図画像（map_clickable.png）を使ったマップ移動の確認。
/// ・refmap-areas: エリアの色分け画像を作り、エリアごとの地点数を出す。
/// ・refmap-locate: スクリーンショットのカーソルが地図画像のどこかを調べる。
/// ・refmap-simulate: 地図画像を拡大したものをマップの絵にして、目的地へのカーソル合わせを試す。
/// </summary>
internal static class MapReferenceCheck
{
    public static int Areas(string templatesDirectory, string? output)
    {
        using MapReference reference = MapReference.Load(templatesDirectory);
        PrintSummary(reference);
        for (int i = 0; i < reference.Definition.Areas.Count; i++)
        {
            string name = reference.Definition.Areas[i].Name;
            Point2d? center = reference.AreaCenter(name);
            var points = reference.PointsIn(name).ToList();
            int icons = reference.Icons.Count(icon => reference.AreaAt(icon.Center.X, icon.Center.Y) == name);
            Console.WriteLine($"  {i + 1,2}. {name}: 中心 {(center is Point2d c ? $"({c.X:F0}, {c.Y:F0})" : "なし")}, " +
                              $"画像のアイコン {icons} 個, 一覧の地点 {points.Count} か所" +
                              (points.Count > 0 ? $"（{string.Join("、", points.Select(point => point.Name))}）" : ""));
        }

        var unknown = reference.Points.Where(point => reference.AreaCenter(point.Area) is null).ToList();
        foreach (MapReferencePoint point in unknown)
        {
            Console.WriteLine($"  [注意] 一覧のエリア「{point.Area}」（{point.Name}）が地図画像のエリアにありません。map_reference.json の Aliases に足してください。");
        }

        string path = output ?? Path.Combine(Path.GetTempPath(), "map_reference_areas.png");
        using Mat image = reference.RenderAreas();
        Cv2.ImWrite(path, image);
        Console.WriteLine($"エリアの色分け画像: {path}");
        return unknown.Count == 0 ? 0 : 3;
    }

    public static int Locate(string templatesDirectory, string target, double? scale)
    {
        using MapReference reference = MapReference.Load(templatesDirectory);
        var options = new MapNavigationOptions();
        List<MapIconTemplate> icons = MapIconTemplate.LoadFrom(Path.Combine(templatesDirectory, MapIconTemplate.DirectoryName));
        if (scale is double value)
        {
            options.ReferenceScale = value;
        }

        IEnumerable<string> files = Directory.Exists(target)
            ? Directory.EnumerateFiles(target).Where(path => path.EndsWith(".jpg") || path.EndsWith(".png")).Order(StringComparer.Ordinal)
            : new[] { target };
        var marks = new List<(Point2d, string)>();
        using MapCursorTemplate? cursorTemplate = MapCursorTemplate.LoadFrom(Path.Combine(templatesDirectory, MapIconTemplate.DirectoryName));
        foreach (string file in files)
        {
            using Mat raw = Cv2.ImRead(file, ImreadModes.Color);
            if (raw.Empty())
            {
                continue;
            }

            using Mat frame = MapVision.ToBaseBgr(raw);
            MapReferenceMatch match = reference.Locate(frame, options);
            string area = reference.AreaAt(match.Cursor.X, match.Cursor.Y) ?? "エリア不明";
            var icon = reference.NearestIcon(match.Cursor, 12);
            Console.WriteLine($"{Path.GetFileName(file)}: 地図画像の ({match.Cursor.X:F0}, {match.Cursor.Y:F0})・{area}, " +
                              $"一致度 {match.Score:F2}（2 番目との差 {match.Margin:F2}）, 倍率 {match.Scale:F2}" +
                              (icon is { } found ? $", 近くのアイコン ({found.Center.X:F0}, {found.Center.Y:F0}) {found.Kind}" : ""));
            marks.Add((match.Cursor, Path.GetFileNameWithoutExtension(file)));

            // 画面のアイコンの並びからも探す。
            var shiftArea = new Rect(options.ShiftX, options.ShiftY, options.ShiftWidth, options.ShiftHeight);
            List<DetectedIcon> detected = MapVision.DetectIcons(frame, icons, shiftArea, options.IconMatchThreshold, options.IconScales);
            Console.WriteLine($"  画面のアイコン {detected.Count} 個: " +
                              string.Join(" ", detected.Select(icon => $"{icon.Kind}({icon.Center.X:F0},{icon.Center.Y:F0})")));
            var cursor = new Point2d(options.CursorX, options.CursorY);
            if (cursorTemplate is not null)
            {
                var foundCursor = cursorTemplate.Find(frame, new Rect(options.CursorX - 120, options.CursorY - 120, 240, 240), 0);
                Console.WriteLine(foundCursor is { } c
                    ? $"  カーソル: 画面の ({c.Center.X:F0}, {c.Center.Y:F0})（一致度 {c.Score:F2}, 倍率 {cursorTemplate.BestScale:F2}）"
                    : "  カーソル: 見つかりません");
            }

            if (reference.LocateByIcons(detected, cursor, options.ReferenceScale, options.ReferenceScaleTolerance) is { } byIcons)
            {
                Console.WriteLine($"  アイコンの並びから: 地図画像の ({byIcons.Cursor.X:F0}, {byIcons.Cursor.Y:F0})・" +
                                  $"{reference.AreaAt(byIcons.Cursor.X, byIcons.Cursor.Y) ?? "エリア不明"}（重なった割合 {byIcons.Score:F2}, 2 番目との差 {byIcons.Margin:F0}, 倍率 {byIcons.Scale:F2}）");
                marks.Add((byIcons.Cursor, "icons"));
            }
            else
            {
                Console.WriteLine("  アイコンの並びからは決まりませんでした。");
            }
        }

        string output = Path.Combine(Path.GetTempPath(), "map_reference_locate.png");
        using Mat image = reference.RenderAreas(marks);
        Cv2.ImWrite(output, image);
        Console.WriteLine($"位置を描いた画像: {output}");
        return 0;
    }

    /// <summary>全体図のスクリーンショットで、島の位置とプレイヤーのアイコン（現在地）を探す。</summary>
    public static int Player(string templatesDirectory, string imagePath)
    {
        using MapReference reference = MapReference.Load(templatesDirectory);
        var options = new MapNavigationOptions();
        using Mat raw = Cv2.ImRead(imagePath, ImreadModes.Color);
        using Mat frame = MapVision.ToBaseBgr(raw);
        var mapArea = new Rect(options.SearchX, options.SearchY, options.SearchWidth, options.SearchHeight);
        (Point2d offset, double scale, double score) = reference.LocateOverview(frame, mapArea);
        Console.WriteLine($"島: 画面の ({offset.X:F0}, {offset.Y:F0}) から {scale:F3} 倍で映っています（一致度 {score:F2}）。");
        var island = new Rect((int)offset.X - 10, (int)offset.Y - 10, (int)(reference.Width * scale) + 20, (int)(reference.Height * scale) + 20).Intersect(mapArea);
        if (reference.FindPlayer(frame, island) is not { } player)
        {
            Console.WriteLine("プレイヤーのアイコン（MapIcons/player.png）がありません。");
            return 3;
        }

        Point2d onReference = (player.Center - offset) * (1 / scale);
        Console.WriteLine($"プレイヤー: 画面の ({player.Center.X:F0}, {player.Center.Y:F0})（一致度 {player.Score:F2}）→ 地図画像の ({onReference.X:F0}, {onReference.Y:F0})・" +
                          $"{reference.AreaAt(onReference.X, onReference.Y) ?? "エリア不明"}");
        string output = Path.Combine(Path.GetTempPath(), "map_reference_player.png");
        using Mat image = reference.RenderAreas(new[] { (onReference, "player") });
        Cv2.ImWrite(output, image);
        Console.WriteLine($"位置を描いた画像: {output}");
        return player.Score >= options.PlayerMatchThreshold ? 0 : 3;
    }

    public static int Simulate(string samplesDirectory, string templatesDirectory, int seed, double scale, double finalScale = 4.4, bool atlasMode = false)
    {
        using MapReference reference = MapReference.Load(templatesDirectory);
        var options = new MapNavigationOptions { ReferenceScale = scale, ReferenceFinalScale = finalScale };
        List<MapIconTemplate> icons = MapIconTemplate.LoadFrom(Path.Combine(templatesDirectory, MapIconTemplate.DirectoryName));
        (Mat World, double Scale, List<(Point2d Position, string Kind)> Icons) Level(double levelScale)
        {
            var world = new Mat();
            Cv2.Resize(reference.Image, world, new Size(), levelScale, levelScale, InterpolationFlags.Cubic);
            return (world, levelScale, reference.Icons.Select(icon => (icon.Center * levelScale, icon.Kind)).ToList());
        }

        // 0: 全体図（島全体が見える）, 1: 移動に使う縮尺, 2: 仕上げの縮尺
        var overviewLevel = Level(0.46);
        overviewLevel.Icons.Clear();
        var levels = new List<(Mat World, double Scale, List<(Point2d Position, string Kind)> Icons)> { overviewLevel, Level(scale) };
        if (finalScale > scale * 1.3)
        {
            levels.Add(Level(finalScale));
        }

        using var sim = new MapSimulation(samplesDirectory, seed, 0.6, levels[1].World, levels[1].Icons);
        sim.SetZoomLevels(levels, 1);
        sim.OverviewLevel = 0;
        using Mat playerIcon = Cv2.ImRead(Path.Combine(templatesDirectory, MapIconTemplate.DirectoryName, MapIconTemplate.PlayerIconName + ".png"), ImreadModes.Color);
        if (!playerIcon.Empty())
        {
            sim.PlayerIcon = new Mat();
            Cv2.Resize(playerIcon, sim.PlayerIcon, new Size(), 1.25, 1.25);
        }
        // 実機に近づける: 入力から画面に出るまで 150ms 遅れ、離した後 120ms 滑り、1 枚取るのに 33ms（30fps）。
        sim.InputLagMilliseconds = 150;
        sim.SlideMilliseconds = 120;
        sim.CaptureMilliseconds = 33;
        var labels = new SimulatedLabelReader(reference, sim, options);
        // 試しの間で覚えたことを使い回す（ファイルには保存しない）。
        var learning = new MapLearning();
        using MapCursorTemplate? cursorTemplate = MapCursorTemplate.LoadFrom(Path.Combine(templatesDirectory, MapIconTemplate.DirectoryName));
        if (cursorTemplate is not null)
        {
            // 実機のカーソル（1.3 倍くらい）を描く。全体図では外側の色の弧なし。
            sim.CursorIcon = new Mat();
            sim.CursorMask = new Mat();
            sim.CursorInnerMask = new Mat();
            Cv2.Resize(cursorTemplate.Image, sim.CursorIcon, new Size(), 1.3, 1.3, InterpolationFlags.Linear);
            Cv2.Resize(cursorTemplate.Mask, sim.CursorMask, new Size(), 1.3, 1.3, InterpolationFlags.Nearest);
            using var keep = new Mat(sim.CursorMask.Size(), MatType.CV_8UC1, Scalar.All(0));
            Cv2.Circle(keep, new Point(sim.CursorMask.Width / 2, (int)(sim.CursorMask.Height * 0.52)), sim.CursorMask.Width / 3, Scalar.All(255), -1);
            Cv2.BitwiseAnd(sim.CursorMask, keep, sim.CursorInnerMask);
        }

        Console.WriteLine($"シミュレーション: 地図画像を {scale:F2} 倍にしたマップ（仕上げ {finalScale:F2} 倍）, アイコン {reference.Icons.Count} 個, seed={seed}");

        if (atlasMode)
        {
            return SimulateAtlas(reference, sim, options, icons, labels, learning, cursorTemplate, seed, scale);
        }

        var random = new Random(seed);
        var order = reference.Icons.Select((icon, index) => index).OrderBy(_ => random.Next()).ToList();
        int landTrials = Math.Min(8, order.Count / 2);
        // 海の上から始める試し（海に出て動けなくなった所から陸へ戻れるか）。
        var seaStarts = new[] { new Point2d(60, 600), new Point2d(950, 650), new Point2d(500, 905) }
            .Where(point => reference.IsWater(point.X, point.Y)).ToList();
        int trials = landTrials + seaStarts.Count;
        int ok = 0;
        for (int trial = 0; trial < trials; trial++)
        {
            (Point2d targetRef, _) = reference.Icons[order[trial < landTrials ? trial * 2 : trial - landTrials]];
            Point2d startRef = trial < landTrials ? reference.Icons[order[trial * 2 + 1]].Center : seaStarts[trial - landTrials];
            string? targetArea = reference.AreaAt(targetRef.X, targetRef.Y);
            // 地図画像で選んだ位置は少しずれていることがある（近くの別のアイコンと迷う）ので、わざとずらす。
            double angle = random.NextDouble() * Math.PI * 2;
            Point2d picked = targetRef + new Point2d(Math.Cos(angle), Math.Sin(angle)) * 9;
            var destination = new MapDestination
            {
                Name = SimulatedLabelReader.IconName(targetRef),
                ReferenceX = picked.X,
                ReferenceY = picked.Y,
                Area = targetArea
            };

            // 少しずらした所から始める（アイコンの真上だと地名の札が出るので）。縮尺はいつも 1 段目から。
            while (sim.CurrentScale > scale * 1.01)
            {
                sim.Press(AutoGameApprication.Controller.SwitchButton.ZL, 0, 0, CancellationToken.None);
            }

            sim.CursorWorld = trial < landTrials ? new Point2d(startRef.X * scale + 57, startRef.Y * scale - 43) : startRef * scale;
            sim.PlayerPosition = sim.CursorWorld * (1 / scale);
            long start = sim.VirtualMilliseconds;
            string result;
            try
            {
                var navigator = new MapNavigator(sim, options, icons, message => Console.WriteLine(Environment.GetEnvironmentVariable("SIM_TRUTH") == "1" ? $"    {message} [本当: {sim.CursorWorld.X / sim.CurrentScale:F0},{sim.CursorWorld.Y / sim.CurrentScale:F0}]" : $"    {message}"), labels, learning, cursorTemplate);
                navigator.AlignToReference(reference, destination, null, CancellationToken.None);
                double error = MapVision.Distance(sim.CursorWorld, targetRef * sim.CurrentScale);
                // ゲームでは輪の中に入ったアイコンを選べる。輪の中で目的地のアイコンが一番近ければ合格。
                Point2d cursorRef = sim.CursorWorld * (1 / sim.CurrentScale);
                bool nearestIsTarget = reference.Icons.OrderBy(icon => MapVision.Distance(icon.Center, cursorRef)).First().Center == targetRef;
                bool good = error <= options.CursorRingRadius && nearestIsTarget;
                ok += good ? 1 : 0;
                result = good ? $"OK（ずれ {error:F1}px）" : $"NG（別の場所 ずれ {error:F0}px）";
            }
            catch (NavigationException exception)
            {
                Point2d truth = sim.CursorWorld * (1 / sim.CurrentScale);
                result = $"NG（{exception.Message}）本当のカーソル: 地図画像の ({truth.X:F0}, {truth.Y:F0})";
            }

            string startName = reference.IsWater(startRef.X, startRef.Y) ? $"海({startRef.X:F0},{startRef.Y:F0})" : reference.AreaAt(startRef.X, startRef.Y) ?? "?";
            Console.WriteLine($"  {trial + 1}. {startName} → {destination.Name}: {result}, " +
                              $"{(sim.VirtualMilliseconds - start) / 1000.0:F1} 秒（仮想時間）");
        }

        foreach ((string key, LearnedMotion motion) in learning.Motion)
        {
            Console.WriteLine($"覚えたこと（縮尺 {key}）: 倍率 {motion.Scale:F2}, 速さ {motion.FullMsPerPixel:F2}ms/px, 止まるまで {motion.SettleMilliseconds:F0}ms, {motion.Runs} 回");
        }

        Console.WriteLine($"札で確かめた地点: {learning.Places.Count} か所");
        Console.WriteLine(ok == trials ? $"結果: OK（{ok}/{trials}）" : $"結果: NG（{ok}/{trials}）");
        return ok == trials ? 0 : 3;
    }

    /// <summary>
    /// 地図作成（左上で原点合わせ → なぞってアイコン記録 → 札の名前を読む）と、その地図の名前で向かう流れを試す。
    /// </summary>
    private static int SimulateAtlas(
        MapReference reference, MapSimulation sim, MapNavigationOptions options, List<MapIconTemplate> icons,
        SimulatedLabelReader labels, MapLearning learning, MapCursorTemplate? cursorTemplate, int seed, double scale)
    {
        Action<string> log = message => Console.WriteLine(Environment.GetEnvironmentVariable("SIM_TRUTH") == "1"
            ? $"    {message} [本当: {sim.CursorWorld.X / sim.CurrentScale:F0},{sim.CursorWorld.Y / sim.CurrentScale:F0}]"
            : $"    {message}");
        var random = new Random(seed);
        sim.CursorWorld = new Point2d(500 * scale, 600 * scale);
        long start = sim.VirtualMilliseconds;
        var navigator = new MapNavigator(sim, options, icons, log, labels, learning, cursorTemplate);
        MapAtlas atlas = navigator.Scan("sim", CancellationToken.None);
        Console.WriteLine($"地図作り: {atlas}, {(sim.VirtualMilliseconds - start) / 1000.0:F0} 秒（仮想時間）, 原点 ({atlas.CornerViewX}, {atlas.CornerViewY})");
        start = sim.VirtualMilliseconds;
        navigator.NameAtlasIcons(atlas, CancellationToken.None);
        Console.WriteLine($"札読み: {atlas.NamedCount}/{atlas.Icons.Count} 個, {(sim.VirtualMilliseconds - start) / 1000.0:F0} 秒（仮想時間）");
        // 読んだ名前が本当にそのアイコンの名前か（地図の座標は走査の左上からなので、名前どうしの並びで確かめる）。
        int distinct = atlas.Icons.Where(icon => icon.Name is not null).Select(icon => icon.Name).Distinct().Count();
        Console.WriteLine($"  名前の重なり: {atlas.NamedCount - distinct} 個（0 が良い）");

        var named = atlas.Icons.Where(icon => icon.Name is not null).OrderBy(_ => random.Next()).Take(8).ToList();
        // 1 周目は座標で向かって道順を覚え、2 周目は覚えた道順で向かう。
        named = named.Concat(named).ToList();
        int ok = 0;
        for (int trial = 0; trial < named.Count; trial++)
        {
            MapIcon target = named[trial];
            if (trial == named.Count / 2)
            {
                Console.WriteLine($"  （ここから 2 周目: 覚えた道順 {atlas.Icons.Count(icon => icon.RouteFromOrigin is not null)} か所）");
            }
            // どこか陸の上から始める。
            (Point2d startRef, _) = reference.Icons[random.Next(reference.Icons.Count)];
            sim.CursorWorld = (startRef + new Point2d(13, -9)) * scale;
            start = sim.VirtualMilliseconds;
            string result;
            try
            {
                new MapNavigator(sim, options, icons, log, labels, learning, cursorTemplate).AlignByAtlasName(atlas, target.Name!, CancellationToken.None);
                Point2d cursorRef = sim.CursorWorld * (1 / sim.CurrentScale);
                (Point2d nearest, _) = reference.Icons.OrderBy(icon => MapVision.Distance(icon.Center, cursorRef)).First();
                bool good = SimulatedLabelReader.IconName(nearest) == target.Name && MapVision.Distance(nearest * scale, sim.CursorWorld) <= options.CursorRingRadius;
                ok += good ? 1 : 0;
                result = good ? "OK" : $"NG（別の場所 {SimulatedLabelReader.IconName(nearest)}）";
            }
            catch (NavigationException exception)
            {
                result = $"NG（{exception.Message}）";
            }

            Console.WriteLine($"  {trial + 1}. → {target.Name}: {result}, {(sim.VirtualMilliseconds - start) / 1000.0:F1} 秒（仮想時間）");
        }

        // 手動の登録: 原点合わせ → 1 回ずつ動かす → アイコンに寄せて札を読む → 登録 → その名前へ向かう。
        var manualAtlas = new MapAtlas { CornerViewX = -options.CursorX, CornerViewY = -options.CursorY };
        var manual = new MapNavigator(sim, options, icons, log, labels, learning, cursorTemplate);
        manual.ManualStart(null, CancellationToken.None);
        manual.ManualOrigin(manualAtlas, CancellationToken.None);
        manual.ManualReset(manualAtlas, CancellationToken.None);
        (Point2d goalRef, _) = reference.Icons.OrderBy(_ => random.Next()).First();
        string? manualName = null;
        for (int step = 0; step < 200; step++)
        {
            Point2d delta = goalRef * scale - sim.CursorWorld;
            if (Math.Abs(delta.X) < 40 && Math.Abs(delta.Y) < 40)
            {
                manual.ManualSnap(manualAtlas, CancellationToken.None);
                manualName = manual.ManualReadName(CancellationToken.None);
                break;
            }

            // 人が画面を見ながら押すつもりで、本当の位置への向きに 1 回ずつ倒す。
            // ときどき「長め」（150ms）も混ぜる。座標は通常 50ms の上下左右 1 回 = 1 マス。
            manual.ManualStep(manualAtlas, Math.Sign(Math.Round(delta.X / 60)), Math.Sign(Math.Round(delta.Y / 60)), step % 7 == 6 ? 150 : 50, 50, CancellationToken.None);
        }

        bool manualOk = false;
        if (manualName is not null)
        {
            MapIcon registered = manual.ManualRegister(manualAtlas, manualName);
            sim.CursorWorld = new Point2d(300 * scale, 500 * scale);
            new MapNavigator(sim, options, icons, log, labels, learning, cursorTemplate).AlignByAtlasName(manualAtlas, manualName, CancellationToken.None);
            Point2d cursorRef = sim.CursorWorld * (1 / sim.CurrentScale);
            manualOk = MapVision.Distance(cursorRef, goalRef) * scale <= options.CursorRingRadius;
            Console.WriteLine($"  1 マス = ({manualAtlas.GridPixelsX:F1}, {manualAtlas.GridPixelsY:F1})px, 画素から見たマス ({registered.X / (manualAtlas.GridPixelsX ?? 1):F1}, {registered.Y / (manualAtlas.GridPixelsY ?? 1):F1})");
            Console.WriteLine($"  手動登録: {registered}, 道順 {registered.RouteFromOrigin?.Count ?? 0} 回 → 向かった結果 {(manualOk ? "OK" : "NG")}");
        }
        else
        {
            Console.WriteLine("  手動登録: 札を読めませんでした NG");
        }

        bool all = ok == named.Count && manualOk;
        Console.WriteLine(all ? $"結果: OK（{ok}/{named.Count}、手動登録 OK）" : $"結果: NG（{ok}/{named.Count}、手動登録 {(manualOk ? "OK" : "NG")}）");
        return all ? 0 : 3;
    }

    private static void PrintSummary(MapReference reference)
    {
        Console.WriteLine($"地図画像 {reference.Width}x{reference.Height}, エリア {reference.Definition.Areas.Count} 個, " +
                          $"画像のアイコン {reference.Icons.Count} 個（ポケセン {reference.Icons.Count(icon => icon.Kind == "pokecenter")}, " +
                          $"羽根 {reference.Icons.Count(icon => icon.Kind == "fly")}）, 一覧の地点 {reference.Points.Count} か所");
        foreach (string name in new[] { "ベイクタウン", "セルクルタウン", "ボウルタウン", "南6番エリア" })
        {
            Console.WriteLine(reference.GuessPosition(name) is { } guess
                ? $"  名前から見積もり: {name} → {guess.Area} ({guess.Position.X:F0}, {guess.Position.Y:F0})"
                : $"  名前から見積もり: {name} → 分からない");
        }

        foreach (string warning in reference.Warnings)
        {
            Console.WriteLine($"  [注意] {warning}");
        }
    }

    /// <summary>
    /// シミュレーション用の文字の読み取り。左から 2 番目の縮尺（倍率 3 未満）のときだけ、画面に見えている各エリアの名前を
    /// そのエリアの真ん中に一番近い画面の場所に出す（本当のカーソル位置から計算するので、いつも正しい）。
    /// </summary>
    internal sealed class SimulatedLabelReader : IMapLabelReader
    {
        private readonly MapReference _reference;
        private readonly MapSimulation _sim;
        private readonly MapNavigationOptions _options;

        public SimulatedLabelReader(MapReference reference, MapSimulation sim, MapNavigationOptions options)
        {
            _reference = reference;
            _sim = sim;
            _options = options;
        }

        public bool IsAvailable => true;

        /// <summary>シミュレーションでのアイコンの名前（札に出る文字）。</summary>
        public static string IconName(Point2d onReference) => $"地点{onReference.X:F0}-{onReference.Y:F0}";

        public IReadOnlyList<MapLabel> Read(Mat baseBgr, Rect area)
        {
            double scale = _sim.CurrentScale;
            var cursor0 = new Point2d(_options.CursorX, _options.CursorY);
            if (area.Bottom <= _options.CursorY && area.Height < 150)
            {
                // 札: カーソルがアイコンの上にあれば、その名前がカーソルの上に出る。
                foreach ((Point2d position, string _) in _sim.Icons)
                {
                    // ゲームと同じく、アイコンがカーソルの輪の中に入っていれば札が出る。
                    if (MapVision.Distance(position, _sim.CursorWorld) <= _options.CursorRingRadius)
                    {
                        Point2d onReference = position * (1 / scale);
                        var reference = _reference.Icons.OrderBy(icon => MapVision.Distance(icon.Center, onReference)).First().Center;
                        return new[] { new MapLabel(IconName(reference), new Rect((int)cursor0.X - 80, (int)cursor0.Y - 110, 160, 34)) };
                    }
                }

                return Array.Empty<MapLabel>();
            }

            if (scale >= 3)
            {
                return Array.Empty<MapLabel>();
            }

            var cursor = new Point2d(_options.CursorX, _options.CursorY);
            Point2d cursorOnReference = _sim.CursorWorld * (1 / scale);
            var best = new Dictionary<string, (Point2d Screen, double Distance)>();
            for (int y = area.Y + 20; y < area.Bottom - 20; y += 20)
            {
                for (int x = area.X + 60; x < area.Right - 60; x += 20)
                {
                    var screen = new Point2d(x, y);
                    Point2d onReference = cursorOnReference + (screen - cursor) * (1 / scale);
                    string? name = _reference.AreaAt(onReference.X, onReference.Y);
                    if (name is null || _reference.AreaCenter(name) is not Point2d center)
                    {
                        continue;
                    }

                    double distance = MapVision.Distance(onReference, center);
                    if (!best.TryGetValue(name, out var current) || distance < current.Distance)
                    {
                        best[name] = (screen, distance);
                    }
                }
            }

            return best.Select(item => new MapLabel(item.Key, new Rect((int)item.Value.Screen.X - 60, (int)item.Value.Screen.Y - 12, 120, 24))).ToList();
        }
    }
}
