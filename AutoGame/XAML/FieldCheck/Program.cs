using System.Diagnostics;
using System.Globalization;
using AutoGameApprication.FieldSearch;
using OpenCvSharp;

// 使い方は README.md を参照。
if (args is ["battles", _, _, _, ..])
{
    return FieldCheck.Battles.Run(args[1], args[2], args[3], args.Length > 4 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 1000);
}

if (args is ["quests", _] or ["quests", _, _])
{
    return FieldCheck.QuestTextCheck.Run(args[1], args.ElementAtOrDefault(2));
}

if (args.Length < 3 || args[0] is not ("scan" or "watch" or "locate" or "terastal" or "odometer" or "minimap" or "travel"))
{
    Console.WriteLine("""
        使い方:
          scan  <ポケモンの設定.json> <画像フォルダー> [出力フォルダー] [何枚おきに見るか] [--cpu]
              画像を 1 枚ずつ調べ、見つけた数・色違いらしい数・止まるはずの場所を表示します。
          watch <ポケモンの設定.json> <画像フォルダー> [出力フォルダー] [何枚おきに見るか]
              画像を映像の代わりにして、アプリと同じ見張りを動かします。
          locate <地図.png> <画像フォルダー> [出力フォルダー] [何枚おきに見るか]
              ミニマップから読んだ場所と向きを positions.csv に書きます。
          terastal <MapIcons のフォルダー> <マップ画面の画像フォルダー> [出力フォルダー] [何枚おきに見るか]
              マップのテラスタルの印と、目的地の旗を探します。
          odometer <地図.png> <画像フォルダー> [出力フォルダー] [何枚おきに見るか]
              ミニマップのずれから積み上げた動いた量を、地図で読んだ場所と比べます。
          minimap <MapIcons のフォルダー> <フィールドの画像フォルダー> <electric など>
              ミニマップの旗と、そのタイプの結晶の印の位置（画面の向き）を並べます。
          travel <map_clickable.png> <回数> [--no-flag] [--walls] [--fly] [--wrong | --inverted]
              作り物のフィールドで、旗の所まで着けるかを確かめます。--fly は飛行で進み、--wrong は始めるボタンが、--inverted は上下の向きが見込みとちがう場合です。
          battles <pokemon_db.json> <記録フォルダー、またはその親> <出力フォルダー> [何ミリ秒おきに見るか]
              戦闘を探し、相手の名前とぶつかる直前の画像の番号を battles.csv に書きます。
          quests <pokemon_db.json> [課題の一覧の画像]
              ブルーレクリエーションの課題の文を読み分け、図鑑から合うタイプを引けるかを確かめます。画像（1280x720）を渡すと、読んだ課題も表示します。
        """);
    return 1;
}

if (args[0] == "minimap")
{
    return FieldCheck.TravelCheck.Minimap(args[1], args.Length > 3 ? args[3] : "normal", Directory.GetFiles(args[2], "*.png"));
}

if (args[0] == "travel")
{
    return FieldCheck.TravelCheck.Travel(args[1], int.Parse(args[2], CultureInfo.InvariantCulture), !args.Contains("--no-flag"), args.Contains("--walls"),
        args.Contains("--fly") ? AutoGameApprication.FieldSearch.TravelStyle.FlyWithZR : AutoGameApprication.FieldSearch.TravelStyle.Glide, args.Contains("--wrong") ? "wrong" : args.Contains("--inverted") ? "inverted" : "");
}

FieldTarget target = args[0] is "locate" or "terastal" or "odometer" ? new FieldTarget() : FieldTarget.Load(args[1]);
List<string> rest = args.Skip(3).Where(value => value != "--cpu").ToList();
string output = rest.Count > 0 ? rest[0] : "field_check";
int step = rest.Count > 1 ? int.Parse(rest[1], CultureInfo.InvariantCulture) : 1;
string[] files = Directory.EnumerateFiles(args[2])
    .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".png")
    .OrderBy(path => path, StringComparer.Ordinal)
    .Where((_, index) => index % step == 0)
    .ToArray();
Directory.CreateDirectory(output);
return args[0] switch { "scan" => Scan(), "watch" => Watch(), "terastal" => FieldCheck.TravelCheck.Map(args[1], files, output), "odometer" => FieldCheck.TravelCheck.Odometer(args[1], files), _ => Locate() };

int Locate()
{
    using var locator = new MinimapLocator(args[1]);
    using var csv = new StreamWriter(Path.Combine(output, "positions.csv"));
    csv.WriteLine("file,x,y,north");
    int read = 0;
    var clock = Stopwatch.StartNew();
    foreach (string path in files)
    {
        using Mat frame = Cv2.ImRead(path);
        if (!frame.Empty() && locator.Locate(frame) is { } here)
        {
            read++;
            csv.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(path)},{here.X:F2},{here.Y:F2},{here.North:F1}"));
        }
    }

    Console.WriteLine($"{files.Length} 枚のうち、場所が読めた画像 {read} 枚（画像の読み込みも入れて 1 枚 {clock.ElapsedMilliseconds / Math.Max(1, files.Length)} ミリ秒）");
    return 0;
}

int Scan()
{
    using var detector = new FieldDetector(target, !args.Contains("--cpu"));
    var confirmer = new ShinyConfirmer();
    var clock = new Stopwatch();
    int field = 0, detections = 0, shiny = 0, confirmed = 0, runs = 0;
    using var csv = new StreamWriter(Path.Combine(output, "detections.csv"));
    csv.WriteLine("file,x,y,width,height,score,shiny_ratio,looks_shiny");
    foreach (string path in files)
    {
        using Mat frame = Cv2.ImRead(path);
        if (frame.Empty() || !FieldScreen.Prepare(frame))
        {
            confirmer.Clear();
            continue;
        }

        field++;
        // 最初の 1 回は準備の時間が入るので、数えない。
        if (runs++ > 0)
        {
            clock.Start();
        }

        List<FieldDetection> found = detector.Detect(frame);
        clock.Stop();
        detections += found.Count;
        foreach (FieldDetection item in found)
        {
            csv.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{Path.GetFileName(path)},{item.Box.X},{item.Box.Y},{item.Box.Width},{item.Box.Height},{item.Score:F3},{item.ShinyRatio:F3},{item.LooksShiny}"));
        }

        bool stop = confirmer.Add(found) is not null;
        confirmed += stop ? 1 : 0;
        if (found.Any(item => item.LooksShiny))
        {
            shiny++;
            FieldScreen.Draw(frame, found);
            Cv2.ImWrite(Path.Combine(output, $"{(stop ? "stop" : "once")}_{Path.GetFileNameWithoutExtension(path)}.jpg"), frame);
        }
    }

    Console.WriteLine($"{detector.Device}: {files.Length} 枚のうちフィールドの画面 {field} 枚、見つけた数 {detections}");
    Console.WriteLine($"色違いらしい体が見えた画像 {shiny} 枚、そのうち止まる条件を満たした画像 {confirmed} 枚");
    Console.WriteLine($"1 枚 {clock.Elapsed.TotalMilliseconds / Math.Max(1, runs - 1):F0} ミリ秒");
    return 0;
}

int Watch()
{
    int next = 0;
    bool Copy(ref long last, out Mat? frame)
    {
        frame = null;
        if (next >= files.Length)
        {
            return false;
        }

        last = next;
        frame = Cv2.ImRead(files[next++]);
        return true;
    }

    using var end = new CancellationTokenSource();
    var watcher = new FieldWatcher(target, Copy, output);
    watcher.StatusChanged += status =>
    {
        Console.WriteLine($"{Path.GetFileName(files[next - 1])} フィールド={status.OnField} 見えている数={status.Visible} {status.Milliseconds:F0} ミリ秒");
        if (next >= files.Length)
        {
            end.Cancel();
        }
    };
    try
    {
        ShinyFound found = watcher.Run(() => Console.WriteLine("→ 操作を止める合図"), end.Token);
        Console.WriteLine($"{Path.GetFileName(files[next - 1])} で色違い候補: {found.Name} 点数 {found.Score:F2} 色の割合 {found.Ratio:F2}");
        Console.WriteLine($"保存した画像: {found.ImagePath}");
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine("最後まで見ましたが、止まりませんでした。");
    }

    return 0;
}
