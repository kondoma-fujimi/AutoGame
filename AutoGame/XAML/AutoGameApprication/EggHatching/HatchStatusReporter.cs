using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AutoGameApprication.EggHatching
{
    /// <summary>自動孵化の今の様子（止まった理由など）。PC の決まった場所のファイルに書き出す。</summary>
    public sealed record HatchStatus(
        string State,
        string Reason,
        string Kind,
        string Step,
        string Screen,
        int Hatched,
        int Restarts,
        string? ImagePath,
        DateTime Time);

    /// <summary>止まった時などの知らせを外へ送る仕組み（メールや Discord など）。送り先が決まったら実装して Notifiers に足す。</summary>
    public interface IHatchNotifier
    {
        void Notify(HatchStatus status);
    }

    /// <summary>
    /// 自動孵化の様子を「ドキュメント\AutoGame\Status」に書き出す。
    /// hatch_status.json は最後の様子（上書き）、hatch_status_log.txt は 1 行ずつ追記、止まった時の画面は images に残す。
    /// PC 側でこのファイルを見れば、止まったことに気づける。
    /// </summary>
    public static class HatchStatusReporter
    {
        public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AutoGame", "Status");

        public static string ImageFolder => Path.Combine(Folder, "images");

        public static string StatusFile => Path.Combine(Folder, "hatch_status.json");

        public static string LogFile => Path.Combine(Folder, "hatch_status_log.txt");

        /// <summary>外へ知らせる仕組み。今は空（送り先が決まったら足す）。</summary>
        public static List<IHatchNotifier> Notifiers { get; } = new();

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static void Write(HatchStatus status)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllText(StatusFile, JsonSerializer.Serialize(status, JsonOptions), new UTF8Encoding(false));
                string line = $"{status.Time:yyyy-MM-dd HH:mm:ss}\t{status.State}\t{status.Kind}\t{status.Step}\t{status.Screen}\t孵した数 {status.Hatched}\tやり直し {status.Restarts}\t{status.Reason}" +
                              (status.ImagePath is null ? "" : $"\t{status.ImagePath}");
                File.AppendAllText(LogFile, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (Exception exception)
            {
                AppLog.Write($"自動孵化の様子をファイルに書けませんでした: {exception.Message}");
            }

            foreach (IHatchNotifier notifier in Notifiers)
            {
                try
                {
                    notifier.Notify(status);
                }
                catch (Exception exception)
                {
                    AppLog.Write($"自動孵化の知らせを送れませんでした: {exception.Message}");
                }
            }
        }
    }
}
