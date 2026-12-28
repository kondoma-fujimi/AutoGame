using System.Text.Json;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace VisionCheck;

/// <summary>地点への移動で起きた問題（札の名前の照合・札の吹き出しの検出・スティックを離すのが遅れたときの数え方）を確かめる。</summary>
internal static class MapMoveCheck
{
    /// <summary>プロジェクトファイル（*.auto_gprjct）の地図の名前が、それぞれ自分自身として読めるか。ファイルは読むだけ。</summary>
    public static int Names(string projectPath, string templateDirectory)
    {
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(projectPath));
        List<string> atlas = json.RootElement.GetProperty("Navigation").GetProperty("Atlas").GetProperty("Icons").EnumerateArray()
            .Select(icon => icon.TryGetProperty("Name", out JsonElement name) ? name.GetString() : null)
            .OfType<string>().Where(name => name.Length > 0).Distinct().ToList();
        // 本体と同じく、地図の名前（先）と地点一覧の名前を合わせて照合する。
        IEnumerable<string> list = MapReference.ParseFlyPointList(File.ReadAllLines(Path.Combine(templateDirectory, new MapReferenceDefinition().FlyPointList)))
            .SelectMany(point => MapNames.ListNames(point.Name)).Where(name => name.Length > 0);
        List<string> known = atlas.Concat(list).ToList();
        int bad = 0;
        foreach (string name in known.Distinct())
        {
            string? best = MapNames.Best(name, known);
            Console.WriteLine($"{name}\t{best ?? "(なし)"}");
            if (best is null || MapNames.Key(best).Replace(":", "") != MapNames.Key(name).Replace(":", ""))
            {
                bad++;
            }
        }

        Console.WriteLine($"結果: {(bad == 0 ? "OK" : "NG")}（{known.Distinct().Count()} 個中 {bad} 個が別の名前・読めない）");
        return bad == 0 ? 0 : 3;
    }

    /// <summary>フォルダーの画像すべてで、カーソルの上の札の吹き出しを探して位置を表示する。crop は画像の中のゲーム画面（x,y,幅,高さ）。</summary>
    public static int Popup(string folder, string? crop)
    {
        var options = new MapNavigationOptions();
        var search = new Rect(options.CursorX + options.PopupOffsetX - 40, options.CursorY + options.PopupOffsetY - 40,
            options.PopupWidth + 80, options.PopupHeight + 80);
        int[]? c = crop?.Split(',').Select(int.Parse).ToArray();
        string[] files = Directory.GetFiles(folder).Where(file => Path.GetExtension(file).ToLowerInvariant() is ".jpg" or ".png").Order().ToArray();
        string[] lines = files.AsParallel().AsOrdered().WithDegreeOfParallelism(4).Select(file =>
        {
            using Mat image = Mat.FromImageData(File.ReadAllBytes(file), ImreadModes.Color);
            using Mat game = c is null ? image.Clone() : new Mat(image, new Rect(c[0], c[1], c[2], c[3])).Clone();
            using var frame = new Mat();
            Cv2.Resize(game, frame, new Size(1280, 720));
            return $"{Path.GetFileName(file)}\t{(MapVision.FindPopupBox(frame, search) is Rect box ? $"{box.X},{box.Y},{box.Width},{box.Height}" : "-")}";
        }).ToArray();
        foreach (string line in lines)
        {
            Console.WriteLine(line);
        }

        return 0;
    }

    /// <summary>作り物のマップで、1 マスの移動のうち 1 回だけ離すのを遅らせ、座標が本当の位置と合うかを確かめる。</summary>
    public static int Hold(string samplesDirectory)
    {
        int bad = 0;
        foreach (int delay in new[] { 0, 40, 174, 638 })
        {
            using var sim = new MapSimulation(samplesDirectory, 3, 0.6);
            sim.CursorWorld = new Point2d(900, 1100);
            var controller = new LateRelease(sim);
            var log = new List<string>();
            var navigator = new MapNavigator(controller, new MapNavigationOptions(), new List<MapIconTemplate>(), log.Add);
            var atlas = new MapAtlas();
            navigator.ManualStart(null, CancellationToken.None);
            navigator.ManualReset(atlas, CancellationToken.None);
            (int X, int Y)[] moves = { (1, 0), (1, 0), (0, 1), (0, 1), (1, 0), (0, 1) };
            foreach ((int x, int y) in moves)
            {
                navigator.ManualStep(atlas, x, y, 50, 50, CancellationToken.None);
            }

            // 1 マスの本当の大きさは、遅れの無い 6 回から測る。
            Point2d start = sim.CursorWorld;
            Point2d startGrid = navigator.ManualGrid;
            double cell = Math.Max(1, (start.X - 900) / startGrid.X);
            controller.Delay = delay;
            navigator.ManualStep(atlas, 1, 0, 50, 50, CancellationToken.None);
            navigator.ManualStep(atlas, 1, 0, 50, 50, CancellationToken.None);
            double truth = (sim.CursorWorld.X - start.X) / cell;
            double counted = navigator.ManualGrid.X - startGrid.X;
            bool good = Math.Abs(truth - counted) < 1;
            bad += good ? 0 : 1;
            Console.WriteLine($"離すのが {delay}ms 遅れ: 本当 {truth:F1} マス, 数えた {counted:F1} マス {(good ? "OK" : "NG")}（1 マス {cell:F1}px）");
            foreach (string line in log.TakeLast(3))
            {
                Console.WriteLine($"    {line}");
            }
        }

        Console.WriteLine($"結果: {(bad == 0 ? "OK" : "NG")}");
        return bad == 0 ? 0 : 3;
    }

    /// <summary>
    /// 吸い付くアイコンと、少しずれた登録座標がある作り物のマップで、地点を順に回る（アプリの「一覧の全地点へ順に移動」と同じ動かし方）。
    /// 着いたと言った所が本当に目的地かも確かめる。
    /// </summary>
    public static int Tour(string samplesDirectory, string templateDirectory, int seed, bool verbose)
    {
        var random = new Random(seed);
        // 地点 60 か所と、札の出ない吸い付くアイコン 50 個（テラスタルなど）。
        var spots = new List<Point2d>();
        while (spots.Count < 110)
        {
            var spot = new Point2d(random.Next(3 * Cell, (Columns - 3) * Cell), random.Next(3 * Cell, (Rows - 3) * Cell));
            if (spots.All(other => MapVision.Distance(other, spot) > 2.2 * Cell))
            {
                spots.Add(spot);
            }
        }

        // 登録した座標は ±0.7 マスほど、ときどき ±2.5 マスほどずれている。
        List<Point2d> grids = spots.Take(60).Select(spot =>
        {
            double error = random.Next(6) == 0 ? 5 : 1.4;
            return new Point2d(spot.X / Cell + (random.NextDouble() - 0.5) * error, spot.Y / Cell + (random.NextDouble() - 0.5) * error);
        }).ToList();
        return Walk(samplesDirectory, templateDirectory, random, seed, spots.Take(60).ToList(), spots.Skip(60).ToList(), grids, 20, verbose) ? 0 : 3;
    }

    /// <summary>
    /// 実機で失敗した「ベイクタウン」と同じ並び: 出発点の座標がずれていて、目的地の手前で別の地点（斜塔）に吸い付き、
    /// その横に札の出ない吸い付くアイコンがある。目的地がその近くの場合と、もっと離れている場合を試す。
    /// </summary>
    public static int Scene(string samplesDirectory, string templateDirectory, bool verbose)
    {
        bool ok = true;
        foreach ((string title, Point2d goal, Point2d miss) in new[]
                 {
                     ("実機と同じ並び", new Point2d(-70, 95), new Point2d()),
                     ("目的地がもっと離れている", new Point2d(-70, 240), new Point2d()),
                     ("札を読んだ後、別の所で探し終わる", new Point2d(-30, 240), new Point2d(-Cell, -Cell)),
                 })
        {
            Console.WriteLine($"{title}:");
            var tower = new Point2d(20 * Cell, 40 * Cell);
            Point2d target = tower + goal;
            Point2d start = tower + new Point2d(12 * Cell, -9 * Cell);
            // 出発点の登録を、目的地に着いたつもりで斜塔の所（miss だけずれた所）に着く分だけずらす。
            Point2d startGrid = (start + goal - miss) * (1.0 / Cell);
            ok &= Walk(samplesDirectory, templateDirectory, new Random(1), 1, new List<Point2d> { start, target, tower },
                new List<Point2d> { tower + new Point2d(-98, 21) },
                new List<Point2d> { startGrid, target * (1.0 / Cell), tower * (1.0 / Cell) }, 1, verbose);
        }

        return ok ? 0 : 3;
    }

    private const int Cell = 30;
    private const int Columns = 65;
    private const int Rows = 66;

    /// <summary>places[0] から始めて、places[1] から順に targets か所へ向かう。others は札の出ない吸い付くアイコン、grids は登録した座標（マス）。</summary>
    private static bool Walk(string samplesDirectory, string templateDirectory, Random random, int seed,
        List<Point2d> places, List<Point2d> others, List<Point2d> grids, int targets, bool verbose)
    {
        string iconDirectory = Path.Combine(templateDirectory, MapIconTemplate.DirectoryName);
        using var low = new Mat(Rows * Cell / 60, Columns * Cell / 60, MatType.CV_8UC3);
        for (int y = 0; y < low.Height; y++)
        {
            for (int x = 0; x < low.Width; x++)
            {
                low.Set(y, x, new Vec3b((byte)random.Next(60, 150), (byte)random.Next(90, 190), (byte)random.Next(60, 150)));
            }
        }

        var world = new Mat();
        Cv2.Resize(low, world, new Size(Columns * Cell, Rows * Cell), 0, 0, InterpolationFlags.Cubic);
        for (int i = 0; i < 900; i++)
        {
            var from = new Point(random.Next(world.Width), random.Next(world.Height));
            Cv2.Line(world, from, from + new Point(random.Next(-60, 60), random.Next(-60, 60)), new Scalar(70, random.Next(80, 140), 130), 3);
        }

        string[] otherIcons = Directory.GetFiles(iconDirectory, "terastal_*.png").Order().ToArray();
        foreach (Point2d spot in others)
        {
            using Mat icon = Mat.FromImageData(File.ReadAllBytes(otherIcons[random.Next(otherIcons.Length)]), ImreadModes.Color);
            icon.CopyTo(world[new Rect((int)spot.X - icon.Width / 2, (int)spot.Y - icon.Height / 2, icon.Width, icon.Height)]);
        }

        using var sim = new MapSimulation(samplesDirectory, seed, 1.15, world, places.Select((spot, i) => (spot, i % 2 == 0 ? "pokecenter" : "fly")).ToList());
        sim.CursorWorld = places[0];
        var controller = new Magnet(sim, places.Concat(others).ToList());
        var options = new MapNavigationOptions { RequirePopupBox = false };
        var atlas = new MapAtlas { GridPixelsX = Cell, GridPixelsY = Cell, GridStepMilliseconds = 50 };
        for (int i = 0; i < places.Count; i++)
        {
            atlas.Icons.Add(new MapIcon
            {
                Id = i + 1, Name = $"地点{i + 100}", Kind = "manual",
                GridX = Math.Round(grids[i].X, 1),
                GridY = Math.Round(grids[i].Y, 1),
            });
        }

        var log = new List<string>();
        var navigator = new MapNavigator(controller, options, MapIconTemplate.LoadFrom(iconDirectory), line => log.Add($"{line} [本当 ({sim.CursorWorld.X / Cell:0.#}, {sim.CursorWorld.Y / Cell:0.#})]"), new PlaceLabels(sim, places))
        {
            LockIcons = MapIconTemplate.LoadFrom(iconDirectory, allLockIcons: true),
        };
        navigator.ManualStart(null, CancellationToken.None);
        int ok = 0, wrong = 0;
        long begun = sim.VirtualMilliseconds;
        for (int i = 1; i <= targets; i++)
        {
            log.Clear();
            bool said;
            try
            {
                said = navigator.AlignFromHere(atlas, atlas.Icons[i].Name!, CancellationToken.None);
            }
            catch (NavigationException exception)
            {
                log.Add(exception.Message);
                said = false;
            }

            bool really = MapVision.Distance(sim.CursorWorld, places[i]) <= options.CursorRingRadius;
            ok += said && really ? 1 : 0;
            wrong += said && !really ? 1 : 0;
            if (!said || !really)
            {
                Console.WriteLine($"  {atlas.Icons[i].Name}: {(said ? "別の場所で着いたと言った" : "着けなかった")}（{navigator.LastAlignFailure}）");
            }

            if (verbose)
            {
                log.ForEach(line => Console.WriteLine($"      {line}"));
            }
        }

        Console.WriteLine($"結果: {ok} / {targets} か所, 別の場所で着いたと言った {wrong} か所, {(sim.VirtualMilliseconds - begun) / 1000.0 / targets:F1} 秒/か所（仮想時間）");
        return wrong == 0 && (targets > 1 || ok == targets);
    }

    /// <summary>カーソルの下の地点の名前を返す。</summary>
    private sealed class PlaceLabels(MapSimulation sim, List<Point2d> places) : IMapLabelReader
    {
        public bool IsAvailable => true;

        public IReadOnlyList<MapLabel> Read(Mat baseBgr, Rect area)
        {
            int index = places.FindIndex(place => MapVision.Distance(place, sim.CursorWorld) <= 12);
            return index < 0 ? Array.Empty<MapLabel>() : new[] { new MapLabel($"地点{index + 100}", new Rect(560, 250, 160, 34)) };
        }
    }

    /// <summary>ゲームと同じく、スティックを離したとき近くのアイコンに吸い付く（短く倒しただけでは抜けられない）。</summary>
    private sealed class Magnet(MapSimulation inner, List<Point2d> spots) : IMapController
    {
        public long NowMilliseconds => inner.NowMilliseconds;

        public void SetLeftStick(byte x, byte y) => inner.SetLeftStick(x, y);

        public void Release()
        {
            inner.Release();
            inner.Wait(20, CancellationToken.None);
            Point2d near = spots.MinBy(spot => MapVision.Distance(spot, inner.CursorWorld));
            if (MapVision.Distance(near, inner.CursorWorld) <= 32)
            {
                inner.CursorWorld = near;
            }
        }

        public void Wait(int milliseconds, CancellationToken cancellationToken) => inner.Wait(milliseconds, cancellationToken);

        public Mat CaptureFrame(CancellationToken cancellationToken) => inner.CaptureFrame(cancellationToken);

        public void Press(AutoGameApprication.Controller.SwitchButton button, int pressMilliseconds, int waitAfterMilliseconds, CancellationToken cancellationToken) =>
            inner.Press(button, pressMilliseconds, waitAfterMilliseconds, cancellationToken);
    }

    /// <summary>スティックを倒した直後に 1 回だけ Delay だけ止まる（記録の処理が詰まったときと同じ）。</summary>
    private sealed class LateRelease(MapSimulation inner) : IMapController
    {
        public int Delay { get; set; }

        public long NowMilliseconds => inner.NowMilliseconds;

        public void SetLeftStick(byte x, byte y)
        {
            inner.SetLeftStick(x, y);
            if (Delay > 0)
            {
                inner.Wait(Delay, CancellationToken.None);
                Delay = 0;
            }
        }

        public void Release() => inner.Release();

        public void Wait(int milliseconds, CancellationToken cancellationToken) => inner.Wait(milliseconds, cancellationToken);

        public Mat CaptureFrame(CancellationToken cancellationToken) => inner.CaptureFrame(cancellationToken);

        public void Press(AutoGameApprication.Controller.SwitchButton button, int pressMilliseconds, int waitAfterMilliseconds, CancellationToken cancellationToken) =>
            inner.Press(button, pressMilliseconds, waitAfterMilliseconds, cancellationToken);
    }
}
