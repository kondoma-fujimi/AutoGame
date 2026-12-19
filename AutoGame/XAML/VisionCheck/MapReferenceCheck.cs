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
        if (scale is double value)
        {
            options.ReferenceScale = value;
        }

        IEnumerable<string> files = Directory.Exists(target)
            ? Directory.EnumerateFiles(target).Where(path => path.EndsWith(".jpg") || path.EndsWith(".png")).Order(StringComparer.Ordinal)
            : new[] { target };
        var marks = new List<(Point2d, string)>();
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
        }

        string output = Path.Combine(Path.GetTempPath(), "map_reference_locate.png");
        using Mat image = reference.RenderAreas(marks);
        Cv2.ImWrite(output, image);
        Console.WriteLine($"位置を描いた画像: {output}");
        return 0;
    }

    public static int Simulate(string samplesDirectory, string templatesDirectory, int seed, double scale)
    {
        using MapReference reference = MapReference.Load(templatesDirectory);
        var options = new MapNavigationOptions { ReferenceScale = scale };
        List<MapIconTemplate> icons = MapIconTemplate.LoadFrom(Path.Combine(templatesDirectory, MapIconTemplate.DirectoryName));
        var world = new Mat();
        Cv2.Resize(reference.Image, world, new Size(), scale, scale, InterpolationFlags.Cubic);
        var worldIcons = reference.Icons.Select(icon => (icon.Center * scale, icon.Kind)).ToList();
        using var sim = new MapSimulation(samplesDirectory, seed, 0.6, world, worldIcons);
        Console.WriteLine($"シミュレーション: 地図画像を {scale:F2} 倍にしたマップ, アイコン {worldIcons.Count} 個, seed={seed}");

        var random = new Random(seed);
        var order = reference.Icons.Select((icon, index) => index).OrderBy(_ => random.Next()).ToList();
        int trials = Math.Min(8, order.Count / 2);
        int ok = 0;
        for (int trial = 0; trial < trials; trial++)
        {
            (Point2d targetRef, _) = reference.Icons[order[trial * 2]];
            (Point2d startRef, _) = reference.Icons[order[trial * 2 + 1]];
            string? targetArea = reference.AreaAt(targetRef.X, targetRef.Y);
            var destination = new MapDestination
            {
                Name = $"{targetArea}({targetRef.X:F0},{targetRef.Y:F0})",
                ReferenceX = targetRef.X,
                ReferenceY = targetRef.Y,
                Area = targetArea
            };

            // 少しずらした所から始める（アイコンの真上だと地名の札が出るので）。
            sim.CursorWorld = new Point2d(startRef.X * scale + 57, startRef.Y * scale - 43);
            long start = sim.VirtualMilliseconds;
            string result;
            try
            {
                var navigator = new MapNavigator(sim, options, icons, message => Console.WriteLine($"    {message}"));
                navigator.AlignToReference(reference, destination, null, CancellationToken.None);
                double error = MapVision.Distance(sim.CursorWorld, targetRef * scale);
                bool good = error <= options.Tolerance + 4;
                ok += good ? 1 : 0;
                result = good ? $"OK（ずれ {error:F1}px）" : $"NG（別の場所 ずれ {error:F0}px）";
            }
            catch (NavigationException exception)
            {
                result = $"NG（{exception.Message}）";
            }

            Console.WriteLine($"  {trial + 1}. {reference.AreaAt(startRef.X, startRef.Y)} → {destination.Name}: {result}, " +
                              $"{(sim.VirtualMilliseconds - start) / 1000.0:F1} 秒（仮想時間）");
        }

        Console.WriteLine(ok == trials ? $"結果: OK（{ok}/{trials}）" : $"結果: NG（{ok}/{trials}）");
        return ok == trials ? 0 : 3;
    }

    private static void PrintSummary(MapReference reference)
    {
        Console.WriteLine($"地図画像 {reference.Width}x{reference.Height}, エリア {reference.Definition.Areas.Count} 個, " +
                          $"画像のアイコン {reference.Icons.Count} 個（ポケセン {reference.Icons.Count(icon => icon.Kind == "pokecenter")}, " +
                          $"羽根 {reference.Icons.Count(icon => icon.Kind == "fly")}）, 一覧の地点 {reference.Points.Count} か所");
        foreach (string warning in reference.Warnings)
        {
            Console.WriteLine($"  [注意] {warning}");
        }
    }
}
