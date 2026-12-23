using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AutoGameApprication.Automation;
using AutoGameApprication.Controller;
using OpenCvSharp;

namespace AutoGameApprication.Dataset
{
    /// <summary>記録の設定。</summary>
    public sealed record GameplayRecordingOptions
    {
        /// <summary>1 秒あたりに保存する画像の枚数。</summary>
        public int FramesPerSecond { get; init; } = 10;

        /// <summary>保存する画像の幅。0 なら元のサイズのまま。</summary>
        public int Width { get; init; } = 640;

        /// <summary>保存する画像の高さ。0 なら元のサイズのまま。</summary>
        public int Height { get; init; } = 360;

        public int JpegQuality { get; init; } = 90;

        /// <summary>コントローラーに接続していない間（Manual も自動操作もしていない間）は画像を保存しない。</summary>
        public bool SkipWhenNoController { get; init; } = true;
    }

    /// <summary>
    /// AI（模倣学習）用に、ゲーム画面とその時のコントローラー入力をセットで保存する。
    ///
    /// 保存先: {保存先}/dataset/{開始日時}_{ラベル}/
    ///   session.json … 記録の情報（ゲームタイトル・解像度・ボタンのビット配置・ラベル一覧など）
    ///   frames.csv   … 1 行 = 画像 1 枚。その瞬間の入力・ラベル・区切り番号
    ///   inputs.csv   … 入力が変わるたびに 1 行（画像の間に押して離したボタンも分かる）
    ///   events.csv   … 開始・ラベル変更・区切り（成功/失敗）・終了
    ///   frames/000000.jpg …
    ///
    /// Manual 操作も自動操作も同じ SwitchController から送られるので、SwitchController.AnyReportSent を見て両方記録する。
    /// </summary>
    public sealed class GameplayRecorder : IDisposable
    {
        public const int FormatVersion = 1;

        private readonly GameplayRecordingOptions _options;
        private readonly LatestFrameCopier _copyLatestFrame;
        private readonly GameSettings _settings;
        private readonly Stopwatch _clock = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentQueue<string> _inputLines = new();
        private readonly ConcurrentQueue<string> _eventLines = new();
        private readonly object _stateLock = new();
        private readonly List<object> _episodes = new();
        private readonly GameplayLabel _firstLabel;
        private Thread? _thread;
        private DateTimeOffset _startedAt;
        private DateTimeOffset? _endedAt;
        private string? _sourceResolution;

        // _stateLock で守る
        private byte[]? _currentReport;
        private InputSource _currentSource = InputSource.None;
        private ushort _buttonsSeen;
        private byte _hatSeen = SwitchButtonExtensions.HatNone;
        private GameplayLabel _label;
        private int _episode;
        private long _episodeStartMs;

        private long _frameCount;
        private long _inputEventCount;
        private long _skippedFrames;
        private long _bytesWritten;
        private long _errorCount;
        private bool _stopped;

        public GameplayRecorder(
            string outputRoot,
            GameplayLabel label,
            GameplayRecordingOptions options,
            LatestFrameCopier copyLatestFrame,
            GameSettings settings)
        {
            _options = options;
            _copyLatestFrame = copyLatestFrame;
            _settings = settings;
            _label = label;
            _firstLabel = label;
            DirectoryPath = Path.Combine(
                outputRoot,
                "dataset",
                $"{DateTime.Now:yyyyMMdd_HHmmss}_{label.Id}");
        }

        private enum InputSource
        {
            None,
            Manual,
            Auto
        }

        /// <summary>この記録の保存フォルダー。</summary>
        public string DirectoryPath { get; }

        public TimeSpan Elapsed => _clock.Elapsed;
        public long FrameCount => Interlocked.Read(ref _frameCount);
        public long InputEventCount => Interlocked.Read(ref _inputEventCount);
        public long SkippedFrames => Interlocked.Read(ref _skippedFrames);
        public long BytesWritten => Interlocked.Read(ref _bytesWritten);
        public long ErrorCount => Interlocked.Read(ref _errorCount);
        public bool IsRunning => _thread is not null && !_stopped;

        public int Episode
        {
            get
            {
                lock (_stateLock)
                {
                    return _episode;
                }
            }
        }

        /// <summary>今の入力元（表示用）: "Manual" / "自動" / "未接続"。</summary>
        public string CurrentSourceText
        {
            get
            {
                lock (_stateLock)
                {
                    return _currentSource switch
                    {
                        InputSource.Manual => "Manual",
                        InputSource.Auto => "自動",
                        _ => "未接続"
                    };
                }
            }
        }

        public void Start()
        {
            if (_thread is not null)
            {
                throw new InvalidOperationException("記録は既に開始されています。");
            }

            Directory.CreateDirectory(Path.Combine(DirectoryPath, "frames"));
            _startedAt = DateTimeOffset.Now;
            _clock.Start();
            AddEvent("start", _label.Id);
            WriteSessionJson();

            SwitchController.AnyReportSent += OnReportSent;
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "AutoGame-GameplayRecorder"
            };
            _thread.Start();
            AppLog.Write($"AI学習用の記録を開始しました: {DirectoryPath}（{_label.DisplayName}）");
        }

        /// <summary>作業ラベルを変える。これ以降の画像に新しいラベルが付く。</summary>
        public void SetLabel(GameplayLabel label)
        {
            lock (_stateLock)
            {
                if (_label.Id == label.Id)
                {
                    return;
                }

                _label = label;
            }

            AddEvent("label", label.Id);
            AppLog.Write($"記録のラベルを変更しました: {label.DisplayName}");
        }

        /// <summary>
        /// ここで 1 回分の作業を区切る（例: 卵を 1 回受け取った、ポケモンを 1 匹捕まえた）。
        /// outcome は "success" / "failure" / "" のどれか。区切り番号（episode）が 1 つ進む。
        /// </summary>
        public void EndEpisode(string outcome)
        {
            long now = _clock.ElapsedMilliseconds;
            int episode;
            string labelId;
            long start;
            lock (_stateLock)
            {
                episode = _episode;
                labelId = _label.Id;
                start = _episodeStartMs;
                _episode++;
                _episodeStartMs = now;
                _episodes.Add(new
                {
                    episode,
                    label = labelId,
                    outcome,
                    start_ms = start,
                    end_ms = now
                });
            }

            AddEvent("episode_end", string.IsNullOrEmpty(outcome) ? episode.ToString(CultureInfo.InvariantCulture) : $"{episode}:{outcome}");
            AppLog.Write($"記録を区切りました: {episode}回目 {OutcomeText(outcome)}");
        }

        public void Stop()
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            SwitchController.AnyReportSent -= OnReportSent;
            CloseLastEpisode();
            _stop.Cancel();
            if (_thread is not null && _thread != Thread.CurrentThread)
            {
                _thread.Join(TimeSpan.FromSeconds(5));
            }

            _clock.Stop();
            _endedAt = DateTimeOffset.Now;
            WriteSessionJson();
            AppLog.Write($"AI学習用の記録を終了しました: 画像{FrameCount}枚 / 入力変化{InputEventCount}回 / {DirectoryPath}");
        }

        /// <summary>最後の区切りから終了までを、結果なしの 1 回分として残す。</summary>
        private void CloseLastEpisode()
        {
            long now = _clock.ElapsedMilliseconds;
            lock (_stateLock)
            {
                if (now <= _episodeStartMs)
                {
                    return;
                }

                _episodes.Add(new
                {
                    episode = _episode,
                    label = _label.Id,
                    outcome = string.Empty,
                    start_ms = _episodeStartMs,
                    end_ms = now
                });
            }
        }

        public void Dispose()
        {
            Stop();
            _stop.Dispose();
        }

        private void OnReportSent(object? sender, ControllerReportEventArgs e)
        {
            InputSource source = e.Report is null ? InputSource.None
                : e.IsAutomatic ? InputSource.Auto
                : InputSource.Manual;
            long now = _clock.ElapsedMilliseconds;

            lock (_stateLock)
            {
                bool sameReport = e.Report is null
                    ? _currentReport is null
                    : _currentReport is not null && _currentReport.AsSpan().SequenceEqual(e.Report);
                if (sameReport && source == _currentSource)
                {
                    return;
                }

                _currentReport = e.Report is null ? null : (byte[])e.Report.Clone();
                _currentSource = source;
                if (_currentReport is not null)
                {
                    _buttonsSeen |= BinaryPrimitives.ReadUInt16LittleEndian(_currentReport);
                    if (_currentReport[2] != SwitchButtonExtensions.HatNone)
                    {
                        _hatSeen = _currentReport[2];
                    }
                }
            }

            Interlocked.Increment(ref _inputEventCount);
            _inputLines.Enqueue(string.Join(',',
                now.ToString(CultureInfo.InvariantCulture),
                SourceId(source),
                FormatReport(e.Report),
                Csv(PressedNames(e.Report)),
                Convert.ToHexString(e.Report ?? Array.Empty<byte>())));
        }

        private void Run()
        {
            StreamWriter? frames = null;
            StreamWriter? inputs = null;
            StreamWriter? events = null;
            try
            {
                frames = OpenCsv("frames.csv", "frame,t_ms,file,label,episode,source,buttons,hat,lx,ly,rx,ry,buttons_seen,hat_seen,pressed");
                inputs = OpenCsv("inputs.csv", "t_ms,source,buttons,hat,lx,ly,rx,ry,pressed,report_hex");
                events = OpenCsv("events.csv", "t_ms,frame,event,value");

                long lastFrameNumber = 0;
                TimeSpan interval = TimeSpan.FromSeconds(1.0 / Math.Clamp(_options.FramesPerSecond, 1, 60));
                TimeSpan next = _clock.Elapsed;
                var encodeParams = new[] { new ImageEncodingParam(ImwriteFlags.JpegQuality, Math.Clamp(_options.JpegQuality, 10, 100)) };

                while (!_stop.IsCancellationRequested)
                {
                    DrainLines(_inputLines, inputs);
                    DrainLines(_eventLines, events);

                    try
                    {
                        if (_copyLatestFrame(ref lastFrameNumber, out Mat? frame) && frame is not null)
                        {
                            using (frame)
                            {
                                SaveFrame(frame, frames, encodeParams);
                            }
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        // 1 枚の保存に失敗しても記録は続ける（ログは最初の 1 回だけ）
                        if (Interlocked.Increment(ref _errorCount) == 1)
                        {
                            AppLog.Write($"AI学習用の記録で画像を保存できませんでした: {exception.Message}");
                        }
                    }

                    next += interval;
                    TimeSpan wait = next - _clock.Elapsed;
                    if (wait < -interval)
                    {
                        // 保存が追いついていない。遅れを取り戻そうと連続保存せず、今から数え直す。
                        next = _clock.Elapsed;
                        wait = TimeSpan.Zero;
                    }

                    if (wait > TimeSpan.Zero)
                    {
                        _stop.Token.WaitHandle.WaitOne(wait);
                    }
                }
            }
            catch (Exception exception)
            {
                AppLog.Write($"AI学習用の記録エラー: {exception.Message}");
            }
            finally
            {
                AddEvent("stop", string.Empty);
                if (inputs is not null)
                {
                    DrainLines(_inputLines, inputs);
                }

                if (events is not null)
                {
                    DrainLines(_eventLines, events);
                }

                frames?.Dispose();
                inputs?.Dispose();
                events?.Dispose();
            }
        }

        private void SaveFrame(Mat frame, StreamWriter frames, ImageEncodingParam[] encodeParams)
        {
            byte[]? report;
            InputSource source;
            ushort buttonsSeen;
            byte hatSeen;
            GameplayLabel label;
            int episode;
            lock (_stateLock)
            {
                report = _currentReport;
                source = _currentSource;
                buttonsSeen = _buttonsSeen;
                hatSeen = _hatSeen;
                label = _label;
                episode = _episode;

                // 次の画像までの「押された」を、今押しているものから数え直す
                _buttonsSeen = report is null ? (ushort)0 : BinaryPrimitives.ReadUInt16LittleEndian(report);
                _hatSeen = report?[2] ?? SwitchButtonExtensions.HatNone;
            }

            if (source == InputSource.None && _options.SkipWhenNoController)
            {
                Interlocked.Increment(ref _skippedFrames);
                return;
            }

            _sourceResolution ??= $"{frame.Width}x{frame.Height}";
            long t = _clock.ElapsedMilliseconds;
            long index = FrameCount;
            string fileName = $"frames/{index:D6}.jpg";

            byte[] jpeg;
            if (_options.Width > 0 && _options.Height > 0 && (frame.Width != _options.Width || frame.Height != _options.Height))
            {
                using var resized = new Mat();
                Cv2.Resize(frame, resized, new OpenCvSharp.Size(_options.Width, _options.Height), 0, 0, InterpolationFlags.Area);
                Cv2.ImEncode(".jpg", resized, out jpeg, encodeParams);
            }
            else
            {
                Cv2.ImEncode(".jpg", frame, out jpeg, encodeParams);
            }

            // Cv2.ImWrite は日本語を含むパスに書けないことがあるので、エンコードしてから書き込む
            File.WriteAllBytes(Path.Combine(DirectoryPath, fileName), jpeg);
            Interlocked.Add(ref _bytesWritten, jpeg.Length);

            frames.WriteLine(string.Join(',',
                index.ToString(CultureInfo.InvariantCulture),
                t.ToString(CultureInfo.InvariantCulture),
                fileName,
                label.Id,
                episode.ToString(CultureInfo.InvariantCulture),
                SourceId(source),
                FormatReport(report),
                buttonsSeen.ToString(CultureInfo.InvariantCulture),
                hatSeen.ToString(CultureInfo.InvariantCulture),
                Csv(PressedNames(buttonsSeen, hatSeen, report))));
            Interlocked.Increment(ref _frameCount);
        }

        private void AddEvent(string name, string value)
        {
            _eventLines.Enqueue(string.Join(',',
                _clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture),
                FrameCount.ToString(CultureInfo.InvariantCulture),
                name,
                Csv(value)));
        }

        private StreamWriter OpenCsv(string fileName, string header)
        {
            // Excel で開いても文字化けしないよう BOM 付き UTF-8 にする
            var writer = new StreamWriter(Path.Combine(DirectoryPath, fileName), append: false, new UTF8Encoding(true))
            {
                AutoFlush = false,
                NewLine = "\n"
            };
            writer.WriteLine(header);
            return writer;
        }

        private static void DrainLines(ConcurrentQueue<string> queue, StreamWriter writer)
        {
            bool wrote = false;
            while (queue.TryDequeue(out string? line))
            {
                writer.WriteLine(line);
                wrote = true;
            }

            if (wrote)
            {
                writer.Flush();
            }
        }

        private void WriteSessionJson()
        {
            GameplayLabel label;
            object[] episodes;
            lock (_stateLock)
            {
                label = _label;
                episodes = _episodes.ToArray();
            }

            var session = new
            {
                format_version = FormatVersion,
                app = "AutoGame",
                game_title = _settings.GameTitle,
                game_title_id = _settings.GameTitleId,
                project_name = _settings.ProjectName,
                started_at = _startedAt.ToString("o", CultureInfo.InvariantCulture),
                ended_at = _endedAt?.ToString("o", CultureInfo.InvariantCulture),
                duration_ms = _clock.ElapsedMilliseconds,
                first_label = _firstLabel.Id,
                last_label = label.Id,
                frames_per_second = _options.FramesPerSecond,
                image_width = _options.Width,
                image_height = _options.Height,
                source_resolution = _sourceResolution,
                jpeg_quality = _options.JpegQuality,
                skip_when_no_controller = _options.SkipWhenNoController,
                frame_count = FrameCount,
                skipped_frames = SkippedFrames,
                input_event_count = InputEventCount,
                error_count = ErrorCount,
                episodes,
                input_format = new
                {
                    report = "8バイト: buttons(uint16 little endian), hat, lx, ly, rx, ry, 0",
                    buttons = Enum.GetValues<SwitchButton>()
                        .Where(button => button.ToMask() != 0)
                        .ToDictionary(button => button.ToString(), button => (int)button.ToMask()),
                    hat = new Dictionary<string, int>
                    {
                        ["up"] = 0,
                        ["up_right"] = 1,
                        ["right"] = 2,
                        ["down_right"] = 3,
                        ["down"] = 4,
                        ["down_left"] = 5,
                        ["left"] = 6,
                        ["up_left"] = 7,
                        ["none"] = SwitchButtonExtensions.HatNone
                    },
                    stick = "0〜255。128が中央。x は 0=左 255=右、y は 0=上 255=下",
                    source = "manual=キーボードでのManual操作 / auto=自動操作 / none=コントローラー未接続",
                    buttons_seen = "前の画像からこの画像までの間に一度でも押されたボタン（短く押して離したボタンも残る）"
                },
                labels = GameplayLabels.All.Select(item => new { id = item.Id, name = item.DisplayName, description = item.Description })
            };

            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            File.WriteAllText(Path.Combine(DirectoryPath, "session.json"), JsonSerializer.Serialize(session, options), new UTF8Encoding(false));
        }

        private static string SourceId(InputSource source) => source switch
        {
            InputSource.Manual => "manual",
            InputSource.Auto => "auto",
            _ => "none"
        };

        /// <summary>buttons,hat,lx,ly,rx,ry の 6 列。未接続ならニュートラル。</summary>
        private static string FormatReport(byte[]? report)
        {
            if (report is null || report.Length < 7)
            {
                return $"0,{SwitchButtonExtensions.HatNone},128,128,128,128";
            }

            ushort buttons = BinaryPrimitives.ReadUInt16LittleEndian(report);
            return string.Join(',',
                buttons.ToString(CultureInfo.InvariantCulture),
                report[2].ToString(CultureInfo.InvariantCulture),
                report[3].ToString(CultureInfo.InvariantCulture),
                report[4].ToString(CultureInfo.InvariantCulture),
                report[5].ToString(CultureInfo.InvariantCulture),
                report[6].ToString(CultureInfo.InvariantCulture));
        }

        private static string PressedNames(byte[]? report)
        {
            if (report is null || report.Length < 7)
            {
                return string.Empty;
            }

            return PressedNames(BinaryPrimitives.ReadUInt16LittleEndian(report), report[2], report);
        }

        /// <summary>人が読む用の入力名（例: "A|DpadUp|LStickUpRight"）。スティックは stickReport の傾きを使う。</summary>
        private static string PressedNames(ushort buttons, byte hat, byte[]? stickReport)
        {
            var names = new List<string>();
            string pressed = PressedNames(buttons, hat);
            if (pressed.Length > 0)
            {
                names.Add(pressed);
            }

            if (stickReport is not null && stickReport.Length >= 7)
            {
                AddStick(names, "LStick", stickReport[3], stickReport[4]);
                AddStick(names, "RStick", stickReport[5], stickReport[6]);
            }

            return string.Join('|', names);
        }

        private static string PressedNames(ushort buttons, byte hat)
        {
            var names = Enum.GetValues<SwitchButton>()
                .Where(button => button.ToMask() != 0 && (buttons & button.ToMask()) != 0)
                .Select(button => button.ToString())
                .ToList();
            string? dpad = hat switch
            {
                0 => "DpadUp",
                1 => "DpadUpRight",
                2 => "DpadRight",
                3 => "DpadDownRight",
                4 => "DpadDown",
                5 => "DpadDownLeft",
                6 => "DpadLeft",
                7 => "DpadUpLeft",
                _ => null
            };
            if (dpad is not null)
            {
                names.Add(dpad);
            }

            return string.Join('|', names);
        }

        private static void AddStick(List<string> names, string name, byte x, byte y)
        {
            const int deadZone = 32;
            var parts = new StringBuilder();
            if (y < 128 - deadZone)
            {
                parts.Append("Up");
            }
            else if (y > 128 + deadZone)
            {
                parts.Append("Down");
            }

            if (x < 128 - deadZone)
            {
                parts.Append("Left");
            }
            else if (x > 128 + deadZone)
            {
                parts.Append("Right");
            }

            if (parts.Length > 0)
            {
                names.Add($"{name}{parts}");
            }
        }

        private static string Csv(string value)
        {
            if (value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0)
            {
                return value;
            }

            return $"\"{value.Replace("\"", "\"\"")}\"";
        }

        public static string OutcomeText(string outcome) => outcome switch
        {
            "success" => "成功",
            "failure" => "失敗",
            _ => string.Empty
        };
    }
}
