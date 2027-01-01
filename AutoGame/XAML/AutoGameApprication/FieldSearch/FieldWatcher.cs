using System.Diagnostics;
using System.IO;
using AutoGameApprication.Automation;
using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    public sealed record FieldWatchStatus(bool OnField, int Visible, int Seen, long Checked, double Milliseconds);

    /// <param name="Position">見えた場所。画面の左端が 0、右端が 1。</param>
    public sealed record ShinyFound(string Name, double Score, double Ratio, double Position, string? ImagePath);

    /// <summary>表示中の映像を見張り続け、色違い候補が見えたら 1 回だけ知らせて終わる。</summary>
    public sealed class FieldWatcher
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);
        private readonly FieldTarget _target;
        private readonly LatestFrameCopier _copyLatestFrame;
        private readonly string _imageFolder;

        public FieldWatcher(FieldTarget target, LatestFrameCopier copyLatestFrame, string imageFolder)
        {
            _target = target;
            _copyLatestFrame = copyLatestFrame;
            _imageFolder = imageFolder;
        }

        /// <summary>AI の準備ができて、見張り始める時に 1 回呼ぶ。</summary>
        public event Action? Ready;

        /// <summary>見張っているスレッドから呼ぶ。</summary>
        public event Action<FieldWatchStatus>? StatusChanged;

        /// <summary>色違い候補が見えるまで続ける。止められたら OperationCanceledException。</summary>
        /// <param name="onFound">見えた直後（画像の保存より前）に呼ぶ。操作をすぐ止めるため。</param>
        public ShinyFound Run(Action onFound, CancellationToken cancellationToken)
        {
            using var detector = new FieldDetector(_target);
            AppLog.Write($"[色違い探し] 「{_target.Name}」を見張り始めました（{detector.Device}）。");
            Ready?.Invoke();
            var confirmer = new ShinyConfirmer();
            long lastFrame = 0, checkedCount = 0;
            int seen = 0;
            var clock = new Stopwatch();
            var lastArrival = Stopwatch.StartNew();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                clock.Restart();
                if (!_copyLatestFrame(ref lastFrame, out Mat? frame) || frame is null)
                {
                    if (lastArrival.Elapsed > TimeSpan.FromSeconds(10))
                    {
                        throw new InvalidOperationException("映像が 10 秒届いていません。キャプチャボードの接続を確認してください。");
                    }

                    cancellationToken.WaitHandle.WaitOne(30);
                    continue;
                }

                lastArrival.Restart();
                using (frame)
                {
                    bool onField = FieldScreen.Prepare(frame);
                    List<FieldDetection> detections = onField ? detector.Detect(frame) : new List<FieldDetection>();
                    checkedCount += onField ? 1 : 0;
                    seen = Math.Max(seen, detections.Count);
                    if (!onField)
                    {
                        confirmer.Clear();
                    }
                    else if (confirmer.Add(detections) is { } shiny)
                    {
                        onFound();
                        return new ShinyFound(_target.Name, shiny.Score, shiny.ShinyRatio, FieldScreen.Position(shiny.Box, frame.Width), SaveImages(frame, detections));
                    }

                    StatusChanged?.Invoke(new FieldWatchStatus(onField, detections.Count, seen, checkedCount, clock.Elapsed.TotalMilliseconds));
                }

                TimeSpan rest = Interval - clock.Elapsed;
                if (rest > TimeSpan.Zero)
                {
                    cancellationToken.WaitHandle.WaitOne(rest);
                }
            }
        }

        /// <summary>元の画面と、枠を描いた画面を残す。枠を描いた方の場所を返す。</summary>
        private string? SaveImages(Mat frame, List<FieldDetection> detections)
        {
            try
            {
                Directory.CreateDirectory(_imageFolder);
                string stem = Path.Combine(_imageFolder, $"shiny_{DateTime.Now:yyyyMMdd_HHmmss}");
                // OpenCV は日本語の入ったパスに書けないことがあるので、一度メモリに作ってから書く。
                Write(stem + ".png", frame);
                using Mat drawn = frame.Clone();
                FieldScreen.Draw(drawn, detections);
                Write(stem + "_box.png", drawn);
                return stem + "_box.png";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OpenCVException)
            {
                AppLog.Write($"[色違い探し] 画面を保存できませんでした: {exception.Message}");
                return null;
            }
        }

        private static void Write(string path, Mat image)
        {
            Cv2.ImEncode(".png", image, out byte[] data);
            File.WriteAllBytes(path, data);
        }
    }
}
