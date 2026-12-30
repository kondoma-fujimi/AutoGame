using System.Diagnostics;
using AutoGameApprication;
using AutoGameApprication.Automation;
using AutoGameApprication.Recording;
using OpenCvSharp;

// 使い方は README.md を参照。
//   dotnet run -- logic             工程に合わせた動画の分け方・上書き・残し方（どの OS でも動く）
//   dotnet run -- fail              書き出しに失敗した時、止める前に理由が届くか（どの OS でも動く）
//   dotnet run -- encode [出力.mp4] [秒]  実際に mp4 を書き出し、読み直して長さ・大きさ・色・向きを確かめる（Windows だけ）
//   dotnet run -- raw 出力.nv12 [秒]      エンコーダーへ渡す画像をそのまま書き出す（ffmpeg などで見る用）

AppLog.EntryAdded += (_, entry) => Console.WriteLine($"  {entry}");
int failures = 0;

switch (args.FirstOrDefault())
{
    case "logic":
        CheckLogic();
        break;
    case "encode":
        CheckEncode(Path.GetFullPath(args.ElementAtOrDefault(1) ?? "video_check.mp4"), int.Parse(args.ElementAtOrDefault(2) ?? "5"));
        break;
    case "fail":
        CheckFailure();
        break;
    case "raw" when args.Length >= 2:
        Record(Path.GetFullPath(args[1]), int.Parse(args.ElementAtOrDefault(2) ?? "3"), (path, _) => new RawEncoder(path));
        break;
    default:
        Console.WriteLine("使い方: dotnet run -- logic | fail | encode [出力.mp4] [秒] | raw 出力.nv12 [秒]");
        return 1;
}

Console.WriteLine(failures == 0 ? "すべて OK" : $"{failures} 件 NG");
return failures == 0 ? 0 : 1;

void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine($"{(ok ? "OK" : "NG")}  {name}{(ok || detail.Length == 0 ? "" : $": {detail}")}");
    failures += ok ? 0 : 1;
}

void CheckLogic()
{
    GameState[] prepare = [GameState.FlyToTown, GameState.GatherParents, GameState.GetEggPower, GameState.StartPicnic,
        GameState.WaitEggGeneration, GameState.SetupParty, GameState.PrepareHatching];
    GameState[] batch = [GameState.Hatching, GameState.CheckShiny, GameState.RefillEgg];
    string prepareText = string.Join(",", prepare);

    // 期待値は「ファイル名（日時は除く）= その動画に入っている工程」
    Scenario("3 回目で色違い", [.. prepare, .. batch, .. batch, GameState.Hatching, GameState.CheckShiny], HatchVideoEnd.Shiny,
        $"1_準備={prepareText}", "2_孵化ループ=RefillEgg,Hatching,CheckShiny", "色違い=RefillEgg,Hatching,CheckShiny");
    Scenario("1 回目で色違い", [.. prepare, GameState.Hatching, GameState.CheckShiny], HatchVideoEnd.Shiny,
        $"1_準備={prepareText}", "色違い=Hatching,CheckShiny");
    Scenario("タマゴが無くなって終わる", [.. prepare, .. batch, .. batch], HatchVideoEnd.Completed,
        $"1_準備={prepareText}", "2_孵化ループ=RefillEgg,Hatching,CheckShiny");
    Scenario("準備の途中で止まる", [GameState.FlyToTown, GameState.GatherParents], HatchVideoEnd.Stopped,
        "1_準備=FlyToTown,GatherParents");
    Scenario("準備を町からやり直す", [GameState.FlyToTown, GameState.GatherParents, .. prepare, GameState.Hatching], HatchVideoEnd.Stopped,
        $"1_準備=FlyToTown,GatherParents,{prepareText}", "途中=Hatching");
    Scenario("孵化の途中で町へ戻った回に色違い", [.. prepare, .. batch, GameState.Hatching, GameState.CheckShiny], HatchVideoEnd.Shiny,
        $"1_準備={prepareText}", "2_孵化ループ=Hatching,CheckShiny", "色違い=RefillEgg,Hatching,CheckShiny");
    Scenario("色違いの確認をやり直してから見つかる", [.. prepare, GameState.Hatching, GameState.CheckShiny, GameState.CheckShiny], HatchVideoEnd.Shiny,
        $"1_準備={prepareText}", "色違い=Hatching,CheckShiny,CheckShiny");
    Scenario("補充で止まる", [.. prepare, .. batch], HatchVideoEnd.Stopped,
        $"1_準備={prepareText}", "2_孵化ループ=Hatching,CheckShiny");
    Scenario("補充をやり直す", [.. prepare, .. batch, GameState.CheckShiny, GameState.RefillEgg, GameState.Hatching, GameState.CheckShiny], HatchVideoEnd.Shiny,
        $"1_準備={prepareText}", "2_孵化ループ=Hatching,CheckShiny", "色違い=RefillEgg,Hatching,CheckShiny");
    Scenario("2 周目の準備は録らない", [.. prepare, .. batch, .. prepare, GameState.Hatching, GameState.CheckShiny], HatchVideoEnd.Shiny,
        $"1_準備={prepareText}", "2_孵化ループ=Hatching,CheckShiny", "色違い=Hatching,CheckShiny");
    // (GameState)(-1) は「色違いを残して孵化を続ける」（色違いの確認の途中で OnShinyKept を呼ぶ）。
    Scenario("色違いを残して続ける", [.. prepare, GameState.Hatching, GameState.CheckShiny, (GameState)(-1), GameState.RefillEgg, GameState.Hatching, GameState.CheckShiny], HatchVideoEnd.Completed,
        $"1_準備={prepareText}", "色違い=Hatching,CheckShiny", "2_孵化ループ=RefillEgg,Hatching,CheckShiny");
    Scenario("後から足した工程（逃がすなど）は録らない", [.. prepare, .. batch, GameState.Stopped, .. prepare], HatchVideoEnd.Stopped,
        $"1_準備={prepareText}", "2_孵化ループ=Hatching,CheckShiny");
}

void Scenario(string name, GameState[] steps, HatchVideoEnd end, params string[] expected)
{
    string folder = Directory.CreateTempSubdirectory("videocheck").FullName;
    FakeClip? current = null;
    var director = new HatchVideoDirector(folder, path => current = new FakeClip(path), _ => { });
    foreach (GameState step in steps)
    {
        if (step == (GameState)(-1))
        {
            director.OnShinyKept();
            continue;
        }

        director.OnStep(step);
        current?.Add(step);
    }

    bool finished = director.Finish(end).Wait(TimeSpan.FromSeconds(10));
    string[] actual = Directory.GetFiles(folder)
        .Select(path => $"{string.Join("_", Path.GetFileNameWithoutExtension(path).Split('_').Where(part => part is "1" or "2" || !part.All(char.IsAsciiDigit)))}={File.ReadAllText(path)}")
        .Order(StringComparer.Ordinal).ToArray();
    Check(name, finished && actual.SequenceEqual(expected.Order(StringComparer.Ordinal)), string.Join(" / ", actual));
    Directory.Delete(folder, recursive: true);
}

// 左上が赤・右上が緑・左下が青・右下が白で、細かい模様の背景と中央の白い四角が動く 1920x1080 の映像を録画する。
bool Record(string path, int seconds, Func<string, VideoFormat, IVideoEncoder>? createEncoder)
{
    // ゲーム画面のように書き出しの手間がかかるよう、細かい模様を毎回ずらして背景にする。
    using var small = new Mat(270, 960, MatType.CV_8UC3);
    Cv2.Randu(small, new Scalar(30, 30, 30), new Scalar(220, 220, 220));
    using var texture = new Mat();
    Cv2.Resize(small, texture, new Size(3840, 1080), interpolation: InterpolationFlags.Cubic);
    using var picture = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
    using var patches = new Mat(1080, 1920, MatType.CV_8UC1, Scalar.Black);
    foreach (Rect patch in new[] { new Rect(0, 0, 400, 300), new Rect(1520, 0, 400, 300), new Rect(0, 780, 400, 300), new Rect(1520, 780, 400, 300) })
    {
        patches.Rectangle(patch, Scalar.White, -1);
    }

    picture.Rectangle(new Rect(0, 0, 400, 300), new Scalar(0, 0, 255), -1);
    picture.Rectangle(new Rect(1520, 0, 400, 300), new Scalar(0, 255, 0), -1);
    picture.Rectangle(new Rect(0, 780, 400, 300), new Scalar(255, 0, 0), -1);
    picture.Rectangle(new Rect(1520, 780, 400, 300), Scalar.White, -1);
    long number = 0;
    bool Copy(ref long last, out Mat? frame)
    {
        using Mat background = texture[new Rect((int)(number * 6 % 1920), 0, 1920, 1080)];
        frame = background.Clone();
        picture.CopyTo(frame, patches);
        frame.Rectangle(new Rect((int)(number * 8 % 1700), 500, 200, 80), Scalar.White, -1);
        last = ++number;
        return true;
    }

    TimeSpan cpu = Process.GetCurrentProcess().TotalProcessorTime;
    var clock = Stopwatch.StartNew();
    VideoRecorder recorder = VideoRecorder.Start(path, Copy, createEncoder);
    Thread.Sleep(TimeSpan.FromSeconds(seconds));
    bool saved = recorder.StopAsync().Result;
    double cores = (Process.GetCurrentProcess().TotalProcessorTime - cpu) / clock.Elapsed;
    Console.WriteLine($"  CPU の使用量: {cores:0.0} コア分（全 {Environment.ProcessorCount} コアの {cores / Environment.ProcessorCount:P0}、映像を作る分も含む）");
    Check("録画して閉じる", saved);
    return saved;
}

// 書き出しがすぐ失敗した時に、StopAsync を呼ばなくても理由が届き、ファイルが残らないこと。
void CheckFailure()
{
    string path = Path.Combine(Path.GetTempPath(), $"VideoCheck_{Guid.NewGuid():N}.mp4");
    using var failed = new ManualResetEventSlim();
    string reason = string.Empty;
    VideoRecorder.Failed += (_, text) =>
    {
        reason = text;
        failed.Set();
    };
    bool Copy(ref long last, out Mat? frame)
    {
        frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        last++;
        return true;
    }

    VideoRecorder recorder = VideoRecorder.Start(path, Copy, (file, _) => new FailingEncoder(file));
    Check("止める前に失敗が届く", failed.Wait(TimeSpan.FromSeconds(3)));
    Check("理由に番号が入る", reason.Contains("0xC00D6D60"), reason);
    Check("保存できなかったと返す", !recorder.StopAsync().Result && !VideoRecorder.IsAnyActive);
    Check("途中のファイルを残さない", !File.Exists(path));
}

void CheckEncode(string path, int seconds)
{
    if (!Record(path, seconds, null))
    {
        return;
    }

    using var capture = new VideoCapture(path);
    Check("動画を開ける", capture.IsOpened());
    Check("大きさは 1920x1080", capture.FrameWidth == 1920 && capture.FrameHeight == 1080, $"{capture.FrameWidth}x{capture.FrameHeight}");
    int count = 0;
    using var frame = new Mat();
    using var middle = new Mat();
    while (capture.Read(frame) && !frame.Empty())
    {
        if (++count == 30)
        {
            frame.CopyTo(middle);
        }
    }

    double expected = seconds * VideoRecorder.FramesPerSecond;
    Check($"枚数は約 {expected:0}", Math.Abs(count - expected) <= expected * 0.15 + 5, count.ToString());
    if (middle.Empty())
    {
        Check("30 枚目がある", false);
        return;
    }

    CheckColor("左上は赤", middle, 200, 150, 0, 0, 255);
    CheckColor("右上は緑", middle, 1720, 150, 0, 255, 0);
    CheckColor("左下は青", middle, 200, 930, 255, 0, 0);
    CheckColor("右下は白", middle, 1720, 930, 255, 255, 255);
    Console.WriteLine($"{path}（{new FileInfo(path).Length / 1024.0 / 1024.0:0.0} MB、{count} 枚）");
}

void CheckColor(string name, Mat image, int x, int y, int blue, int green, int red)
{
    Vec3b color = image.At<Vec3b>(y, x);
    bool ok = Math.Abs(color.Item0 - blue) < 50 && Math.Abs(color.Item1 - green) < 50 && Math.Abs(color.Item2 - red) < 50;
    Check(name, ok, $"B{color.Item0} G{color.Item1} R{color.Item2}");
}

/// <summary>入った工程の名前をファイルに書くだけの動画。</summary>
internal sealed class FakeClip(string path) : IVideoClip
{
    private readonly List<GameState> _steps = [];
    private bool _stopped;

    public string FilePath => path;

    public void Add(GameState step)
    {
        if (!_stopped)
        {
            _steps.Add(step);
        }
    }

    public async Task<bool> StopAsync(TimeSpan tail = default)
    {
        _stopped = true;
        await Task.Delay(20);
        await File.WriteAllTextAsync(path, string.Join(",", _steps));
        return true;
    }
}

/// <summary>実機の PC で GPU を使った時と同じ、メッセージのない例外で失敗する。</summary>
internal sealed class FailingEncoder(string path) : IVideoEncoder
{
    private readonly FileStream _file = File.Create(path);

    public bool TryWrite(ReadOnlySpan<byte> nv12, TimeSpan timestamp, TimeSpan duration) =>
        throw new System.Runtime.InteropServices.COMException(string.Empty, unchecked((int)0xC00D6D60));

    public void Finish()
    {
    }

    public void Dispose() => _file.Dispose();
}

internal sealed class RawEncoder(string path) : IVideoEncoder
{
    private readonly FileStream _file = File.Create(path);

    public bool TryWrite(ReadOnlySpan<byte> nv12, TimeSpan timestamp, TimeSpan duration)
    {
        _file.Write(nv12);
        return true;
    }

    public void Finish() => _file.Dispose();

    public void Dispose() => _file.Dispose();
}
