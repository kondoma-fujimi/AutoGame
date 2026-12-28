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
