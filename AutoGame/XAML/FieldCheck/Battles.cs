using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AutoGameApprication.BlueberryQuests;
using AutoGameApprication.EggHatching;
using AutoGameApprication.FieldSearch;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace FieldCheck;

/// <summary>「画面と操作の記録」から戦闘を探し、相手の名前と、ぶつかる直前の画像の番号を battles.csv に書く。</summary>
internal static class Battles
{
    /// <summary>コマンドの 4 行（たたかう・ポケモン・バッグ・にげる）。どれか 1 行だけが黄色い。</summary>
    private static readonly Rect[] Commands = [new(1110, 474, 120, 36), new(1110, 532, 120, 36), new(1110, 590, 120, 36), new(1110, 648, 120, 36)];

    private const int NameReads = 5;

    public static int Run(string database, string records, string output, int step)
    {
        if (!WindowsOcrLabelReader.Shared.IsAvailable)
        {
            Console.WriteLine("日本語の文字認識が使えません。");
            return 1;
        }

        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(database));
        List<string> names = json.RootElement.GetProperty("pokemon").EnumerateArray().Select(item => item.GetProperty("name").GetString()!).ToList();
        var reader = new SpeciesReader(WindowsOcrLabelReader.Shared, names);
        string[] sessions = File.Exists(Path.Combine(records, "frames.csv"))
            ? [records]
            : Directory.GetDirectories(records).Where(folder => File.Exists(Path.Combine(folder, "frames.csv"))).Order(StringComparer.Ordinal).ToArray();
        var lines = new ConcurrentDictionary<string, List<string>>();
        Parallel.ForEach(sessions, new ParallelOptions { MaxDegreeOfParallelism = 4 }, session => lines[session] = Read(session, reader, step));
        Directory.CreateDirectory(output);
        string path = Path.Combine(output, "battles.csv");
        File.WriteAllLines(path, lines.OrderBy(item => item.Key, StringComparer.Ordinal).SelectMany(item => item.Value)
            .Prepend("session,name,votes,reads,last_field,first_command,names,color,star"), new UTF8Encoding(true));
        int all = lines.Values.Sum(value => value.Count);
        Console.WriteLine($"記録 {sessions.Length} 個、戦闘 {all} 回 → {path}");
        return 0;
    }

    private static List<string> Read(string session, SpeciesReader reader, int step)
    {
        List<(int Frame, long Time, string File)> frames = File.ReadLines(Path.Combine(session, "frames.csv")).Skip(1)
            .Select(line => line.Split(','))
            .Where(cells => cells.Length > 2 && int.TryParse(cells[0], out _) && long.TryParse(cells[1], out _))
            .Select(cells => (int.Parse(cells[0], CultureInfo.InvariantCulture), long.Parse(cells[1], CultureInfo.InvariantCulture), cells[2]))
            .ToList();
        var found = new List<string>();
        for (int index = 0; index < frames.Count;)
        {
            if (!IsCommand(session, frames[index].File))
            {
                // step ミリ秒ごとに見る。戦闘のコマンドは、名前を読むだけでも数秒は出ている。
                long next = frames[index].Time + step;
                while (index < frames.Count && frames[index].Time < next)
                {
                    index++;
                }

                continue;
            }

            int first = index, hit = index;
            while (first > 0 && frames[index].Time - frames[first - 1].Time <= step && IsCommand(session, frames[first - 1].File))
            {
                first--;
            }

            var votes = new List<string>();
            int reads = 0;
            for (int at = first; at < frames.Count && reads < NameReads && frames[at].Time - frames[first].Time < 15000; at++)
            {
                using Mat? frame = Load(session, frames[at].File);
                if (frame is null || !IsCommand(frame))
                {
                    continue;
                }

                reads++;
                if (reader.Read(frame) is { } name)
                {
                    votes.Add(name);
                }
            }

            // ぶつかる直前の、フィールドの最後の画像。
            int field = first - 1;
            while (field >= 0 && frames[first].Time - frames[field].Time < 20000 && !IsField(session, frames[field].File))
            {
                field--;
            }

            bool hasField = field >= 0 && frames[first].Time - frames[field].Time < 20000;
            var intro = new EncounterWatcher();
            for (int at = Math.Max(field, 0); hasField && at <= first; at++)
            {
                using Mat? frame = Load(session, frames[at].File);
                if (frame is not null)
                {
                    intro.Add(frame, frames[at].Time);
                }
            }

            var best = votes.GroupBy(name => name).OrderByDescending(group => group.Count()).FirstOrDefault();
            found.Add(string.Join(",", Path.GetFileName(session), best?.Key ?? string.Empty, best?.Count() ?? 0, reads,
                hasField ? frames[field].Frame : -1, frames[first].Frame, string.Join("/", votes.Distinct()),
                intro.SawIntro ? intro.LooksShiny ? "shiny" : "normal" : "unknown", intro.Brightest.ToString("F4", CultureInfo.InvariantCulture)));

            // フィールドに戻るまでは同じ戦闘。
            for (index = hit + 1; index < frames.Count && !IsField(session, frames[index].File);)
            {
                long next = frames[index].Time + step;
                while (index < frames.Count && frames[index].Time < next)
                {
                    index++;
                }
            }
        }

        return found;
    }

    private static Mat? Load(string session, string file)
    {
        string path = Path.Combine(session, file);
        Mat frame = File.Exists(path) ? Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color) : new Mat();
        if (frame.Width == 1280 && frame.Height == 720)
        {
            return frame;
        }

        frame.Dispose();
        return null;
    }

    private static bool IsCommand(string session, string file)
    {
        using Mat? frame = Load(session, file);
        return frame is not null && IsCommand(frame);
    }

    private static bool IsCommand(Mat frame) =>
        !FieldScreen.IsBrightField(frame) && Commands.Count(row => BattleScreen.IsSelected(frame, row, 180)) == 1;

    private static bool IsField(string session, string file)
    {
        using Mat? frame = Load(session, file);
        return frame is not null && FieldScreen.IsBrightField(frame);
    }
}
