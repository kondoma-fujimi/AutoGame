using System.Text.RegularExpressions;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using OpenCvSharp;
using VisionCheck;

// 使い方は README.md を参照。
// VisionCheck フォルダーで `dotnet run -- <コマンド>` として実行する。

const string DefaultTemplates = "../AutoGameApprication/VisionTemplates/SV";
string[] imageExtensions = [".png", ".jpg", ".jpeg", ".bmp"];

if (args.Length == 0)
{
    PrintUsage();
    return 1;
}

try
{
    return args[0] switch
    {
        "eval" when args.Length >= 2 => Evaluate(args[1], TemplateDir(args, 2)),
        "classify" when args.Length >= 2 => ClassifyPath(args[1], TemplateDir(args, 2)),
        "simulate" => MapSimulationRunner.Run("samples/SV/Map", DefaultTemplates,
            args.Length >= 2 ? int.Parse(args[1]) : 1, args.Length >= 3 ? double.Parse(args[2]) : 0.6),
        "refmap-areas" => MapReferenceCheck.Areas(DefaultTemplates, args.Length >= 2 ? args[1] : null),
        "refmap-locate" when args.Length >= 2 => MapReferenceCheck.Locate(DefaultTemplates, args[1], args.Length >= 3 ? double.Parse(args[2]) : null),
        "refmap-player" when args.Length >= 2 => MapReferenceCheck.Player(DefaultTemplates, args[1]),
        "atlas-simulate" => MapReferenceCheck.Simulate("samples/SV/Map", DefaultTemplates,
            args.Length >= 2 ? int.Parse(args[1]) : 1, 2.2, 2.2, atlasMode: true),
        "refmap-simulate" => MapReferenceCheck.Simulate("samples/SV/Map", DefaultTemplates,
            args.Length >= 2 ? int.Parse(args[1]) : 1, args.Length >= 3 ? double.Parse(args[2]) : 2.2,
            args.Length >= 4 ? double.Parse(args[3]) : 4.4),
        "move-names" when args.Length >= 2 => MapMoveCheck.Names(args[1], DefaultTemplates),
        "move-popup" when args.Length >= 2 => MapMoveCheck.Popup(args[1], args.Length >= 3 ? args[2] : null),
        "move-tour" => MapMoveCheck.Tour("samples/SV/Map", DefaultTemplates, args.Length >= 2 ? int.Parse(args[1]) : 1, args.Length >= 3),
        "move-scene" => MapMoveCheck.Scene("samples/SV/Map", DefaultTemplates, args.Length >= 2),
        "move-hold" => MapMoveCheck.Hold("samples/SV/Map"),
        "box" when args.Length >= 2 => BoxCheck(args[1], args.Length >= 3 ? args[2] : null),
        "crop" when args.Length >= 7 => Crop(args[1], int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]), int.Parse(args[5]), args[6]),
        _ => Usage()
    };
}
catch (Exception exception)
{
    Console.Error.WriteLine($"エラー: {exception.Message}"); if (Environment.GetEnvironmentVariable("SIM_TRUTH") == "1") Console.Error.WriteLine(exception);
    return 2;
}

int Usage()
{
    PrintUsage();
    return 1;
}

static void PrintUsage()
{
    Console.WriteLine("""
        使い方:
          eval <サンプルフォルダー> [テンプレートフォルダー]
              サンプルフォルダー直下の「画面名フォルダー」(MainMenu, Box, Unknown など)の画像を判定し、正解率を表示します。
              ファイル名に「.cursor2」のように書くと、カーソル位置(0始まり)も確認します。
          classify <画像またはフォルダー> [テンプレートフォルダー]
              画像を判定して、各画面の一致度を表示します。
          box <画像またはフォルダー> [見本のアイコン.png]
              ボックス画面のカーソル位置・ポケモンのいる欄・色違いマークの値を表示します（見本のアイコンを渡すと各マスの似ている度合いも表示）。
          crop <画像> <x> <y> <幅> <高さ> <出力.png>
              画像を 1280x720 に合わせてから指定範囲を切り出し、テンプレート画像(グレースケール)として保存します。
          move-names <プロジェクトファイル>
              地図の名前と地点一覧の名前が、それぞれ自分の名前として読めるかを確かめます（ファイルは読むだけ）。
          move-popup <画像のフォルダー> [x,y,幅,高さ]
              カーソルの上の札の吹き出しを探して位置を表示します。画像にゲーム以外の部分があれば、ゲーム画面の範囲を渡します。
          move-tour [seed] [log]
              吸い付くアイコンと少しずれた登録座標がある作り物のマップで、20 か所を順に回って着けた数を表示します。
          move-scene [log]
              途中で別の地点に吸い付く並び（実機で失敗したもの）を作り、目的地に着けるかを確かめます。
          move-hold
              スティックを離すのが遅れたときに、動いた分だけ座標を数えるかを、作り物のマップで確かめます。
          simulate [seed] [速さ px/ms]
              作り物のマップで、そらをとぶアイコンの地図作りと目的地へのカーソル合わせを確かめます。
          refmap-areas [出力.png]
              地図画像（map_clickable.png）のエリア分けを色分けした画像を作り、エリアごとの地点数を表示します。
          refmap-locate <画像またはフォルダー> [倍率]
              マップ画面のスクリーンショットのカーソルが、地図画像のどこ（どのエリア）かを表示します。倍率の既定値は 2.2。
          refmap-player <全体図の画像>
              一番縮小したマップのスクリーンショットで、プレイヤーのアイコン（MapIcons/player.png）から現在地（地図画像の位置・エリア）を調べます。
          refmap-simulate [seed] [倍率] [仕上げの倍率]
              地図画像を拡大したマップで、地図画像の目的地へカーソルを合わせる動きを確かめます。
              既定は 2 番目の縮尺（2.2）で地名を確かめながら動かし、近くで 3 番目（4.4）に拡大して合わせます。
          atlas-simulate [seed]   地図作成（左上で原点合わせ・札の名前読み）と、その地図の名前で向かう流れを試す
        テンプレートフォルダーの既定値: ../AutoGameApprication/VisionTemplates/SV
        """);
}

string TemplateDir(string[] arguments, int index) => arguments.Length > index ? arguments[index] : DefaultTemplates;

IEnumerable<string> Images(string directory) =>
    Directory.EnumerateFiles(directory)
        .Where(path => imageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()))
        .Order(StringComparer.Ordinal);

int Evaluate(string samplesDirectory, string templatesDirectory)
{
    using TemplateVisionAnalyzer analyzer = TemplateVisionAnalyzer.Load(templatesDirectory);
    int total = 0;
    int passed = 0;
    foreach (string screenDirectory in Directory.EnumerateDirectories(samplesDirectory).Order(StringComparer.Ordinal))
    {
        string folderName = Path.GetFileName(screenDirectory);
        if (!Enum.TryParse(folderName, out GameScreen expected))
        {
            Console.WriteLine($"[スキップ] フォルダー名が画面名ではありません: {folderName}");
            continue;
        }

        foreach (string imagePath in Images(screenDirectory))
        {
            using Mat image = Cv2.ImRead(imagePath, ImreadModes.Color);
            ScreenClassification result = analyzer.Classify(image);
            int? expectedCursor = ExpectedCursor(imagePath);
            bool ok = result.Screen == expected && (expectedCursor is null || expectedCursor == result.CursorIndex);
            total++;
            if (ok)
            {
                passed++;
            }

            string cursorText = expectedCursor is null ? "" : $" (期待カーソル={expectedCursor})";
            Console.WriteLine($"{(ok ? "OK  " : "NG  ")}{folderName}/{Path.GetFileName(imagePath)}{cursorText}: {result.Describe()}");
        }
    }

    Console.WriteLine();
    Console.WriteLine($"結果: {passed}/{total} 枚が正解");
    return passed == total ? 0 : 3;
}

static int? ExpectedCursor(string path)
{
    Match match = Regex.Match(Path.GetFileName(path), @"\.cursor(\d+)\.");
    return match.Success ? int.Parse(match.Groups[1].Value) : null;
}

int ClassifyPath(string path, string templatesDirectory)
{
    using TemplateVisionAnalyzer analyzer = TemplateVisionAnalyzer.Load(templatesDirectory);
    IEnumerable<string> paths = Directory.Exists(path) ? Images(path) : [path];
    foreach (string imagePath in paths)
    {
        using Mat image = Cv2.ImRead(imagePath, ImreadModes.Color);
        if (image.Empty())
        {
            Console.WriteLine($"{imagePath}: 画像を読み込めません");
            continue;
        }

        Console.WriteLine($"{Path.GetFileName(imagePath)}: {analyzer.Classify(image).Describe()}");
    }

    return 0;
}

static int Crop(string imagePath, int x, int y, int width, int height, string outputPath)
{
    using Mat image = Cv2.ImRead(imagePath, ImreadModes.Grayscale);
    if (image.Empty())
    {
        throw new InvalidDataException($"画像を読み込めません: {imagePath}");
    }

    using var normalized = new Mat();
    InterpolationFlags interpolation = image.Width > 1280 ? InterpolationFlags.Area : InterpolationFlags.Linear;
    Cv2.Resize(image, normalized, new Size(1280, 720), 0, 0, interpolation);
    using var cropped = new Mat(normalized, new Rect(x, y, width, height));
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
    Cv2.ImWrite(outputPath, cropped);
    Console.WriteLine($$"""
        保存しました: {{outputPath}}
        templates.json に追加する例:
          { "file": "{{Path.GetFileName(outputPath)}}", "x": {{x}}, "y": {{y}}, "width": {{width}}, "height": {{height}}, "margin": 16 }
        """);
    return 0;
}

int BoxCheck(string path, string? iconPath)
{
    using Mat? icon = iconPath is null ? null : Cv2.ImRead(iconPath, ImreadModes.Unchanged);
    using IconFeature? reference = icon is null ? null : BoxScreenVision.ExtractIcon(icon);
    if (iconPath is not null && reference is null)
    {
        Console.WriteLine("見本のアイコンから絵を取り出せませんでした。");
    }

    string[] files = Directory.Exists(path)
        ? Directory.GetFiles(path).Where(file => imageExtensions.Contains(Path.GetExtension(file).ToLowerInvariant())).OrderBy(file => file).ToArray()
        : [path];
    foreach (string file in files)
    {
        using Mat image = Cv2.ImRead(file, ImreadModes.Color);
        using Mat baseBgr = BoxScreenVision.ToBase(image);
        BoxPosition cursor = BoxScreenVision.DetectCursor(baseBgr, out double cursorScore);
        Console.WriteLine($"{Path.GetFileName(file)}: カーソル={cursor}（黄色 {cursorScore:F2}）  色違いマーク={BoxScreenVision.ShinyMarkScore(baseBgr, BoxScreenVision.DefaultShinyMarkArea):F3}");
        var party = Enumerable.Range(0, BoxScreenVision.PartyCount)
            .Select(i => BoxScreenVision.IsOccupied(baseBgr, BoxPosition.PartySlot(i)) ? "■" : "□");
        Console.WriteLine($"  手持ち: {string.Concat(party)}");
        for (int row = 0; row < BoxScreenVision.Rows; row++)
        {
            var cells = Enumerable.Range(0, BoxScreenVision.Columns).Select(column =>
            {
                BoxPosition position = BoxPosition.Cell(row, column);
                double occupancy = BoxScreenVision.OccupancyScore(baseBgr, position);
                string mark = occupancy >= BoxScreenVision.OccupiedThreshold ? "■" : "□";
                return reference is null || occupancy < BoxScreenVision.OccupiedThreshold
                    ? $"{mark}{occupancy:F2}"
                    : $"{mark}{BoxScreenVision.IconSimilarity(baseBgr, position, reference):F2}";
            });
            Console.WriteLine($"  {row + 1}段目: {string.Join(" ", cells)}");
        }
    }

    return 0;
}
