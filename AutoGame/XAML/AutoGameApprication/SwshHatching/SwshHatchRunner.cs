using System.Diagnostics;

namespace AutoGameApprication.SwshHatching
{
    /// <summary>剣盾の孵化の段階。</summary>
    public enum SwshHatchPhase
    {
        /// <summary>自転車でぐるぐる回り、「おや…？」が出るのを待つ。</summary>
        Riding,

        /// <summary>「おや…？」が出た。スティックを放して「うまれた」が出るのを待つ。</summary>
        Hatching,

        /// <summary>「うまれた」が出た。会話が消えるのを待つ（消えたら 1 個おわり）。</summary>
        Born
    }

    /// <summary>画面の下の会話の文字が、どの場面のものか。</summary>
    public enum SwshDialogKind
    {
        None,
        Oya,
        Born
    }

    /// <summary>剣盾の孵化の待ち時間など。</summary>
    public sealed record SwshHatchOptions
    {
        /// <summary>孵すタマゴの数（手持ちのタマゴの数）。</summary>
        public int EggCount { get; init; } = 1;

        /// <summary>スティックを 1 方向に倒しておく時間。8 方向で 1 周。長いほど大きな円になる。</summary>
        public TimeSpan CircleStep { get; init; } = TimeSpan.FromMilliseconds(130);

        /// <summary>走りながら B を押して加速（Bダッシュ）する間隔。0 なら加速しない。</summary>
        public TimeSpan DashInterval { get; init; } = TimeSpan.FromSeconds(5);

        /// <summary>この時間走っても次の「おや…？」が出なければ止める。</summary>
        public TimeSpan RideTimeout { get; init; } = TimeSpan.FromMinutes(15);

        /// <summary>「おや…？」の後、「うまれた」が読めるまで待つ最大の時間。</summary>
        public TimeSpan HatchTimeout { get; init; } = TimeSpan.FromSeconds(60);

        /// <summary>「うまれた」が消えてから、この時間だけ消えたままなら 1 個おわりとみなす。</summary>
        public TimeSpan DialogGone { get; init; } = TimeSpan.FromSeconds(2);

        /// <summary>会話を送る B を押す間隔。</summary>
        public TimeSpan PressInterval { get; init; } = TimeSpan.FromMilliseconds(1200);
    }

    /// <summary>
    /// 剣盾の孵化がゲームに対してすること。本番はコントローラーとキャプチャ映像、確認用は作り物のゲームをつなぐ。
    /// </summary>
    public interface ISwshHatchGame
    {
        /// <summary>左スティックを倒す（0x00 = 左/上、0x80 = まんなか、0xFF = 右/下）。dash が true なら、倒したまま B も押す（自転車の加速）。</summary>
        void TiltStick(byte x, byte y, bool dash = false);

        /// <summary>スティックとボタンを放す。</summary>
        void Release();

        /// <summary>B を 1 回押す。</summary>
        void PressB(CancellationToken cancellationToken);

        /// <summary>会話の欄を読み終わっていれば返す。まだ読んでいる途中なら null（待たずにすぐ戻る）。</summary>
        SwshDialog? TryReadDialog();
    }

    /// <summary>孵化が続けられないので止めた。</summary>
    public sealed class SwshHatchException : Exception
    {
        public SwshHatchException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// ソード・シールドの自動孵化。タマゴを手持ちに持ち、自転車に乗った状態から始める。
    /// ぐるぐる走る → 「おや…？」 → 演出 → 「うまれた」 → 会話が消える、で 1 個。決めた数だけ繰り返す。
    ///
    /// SV 用の HatchStepRunner.Hatch は、走る前に SV のマップとボックスを開き、右スティックで視点を回して円を描くので、
    /// 視点が動かない剣盾の道路では使えない。そのため別に作り、会話を文字で読んで数える考え方だけを同じにしている。
    /// 押すボタンは B だけ（A だとニックネームの入力や、人との会話に入ることがあるため）。
    /// </summary>
    public sealed class SwshHatchRunner
    {
        // この順に倒すと、その場で時計回りに 1 周する。
        private static readonly (byte X, byte Y)[] CircleDirections =
        {
            (0x80, 0x00), // 上
            (0xFF, 0x00), // 右上
            (0xFF, 0x80), // 右
            (0xFF, 0xFF), // 右下
            (0x80, 0xFF), // 下
            (0x00, 0xFF), // 左下
            (0x00, 0x80), // 左
            (0x00, 0x00)  // 左上
        };

        private readonly ISwshHatchGame _game;
        private readonly SwshHatchOptions _options;
        private readonly Action<string> _log;
        private string _lastText = string.Empty;

        public SwshHatchRunner(ISwshHatchGame game, SwshHatchOptions options, Action<string> log)
        {
            _game = game;
            _options = options;
            _log = log;
        }

        /// <summary>段階か、孵った数が変わった時に呼ばれる。</summary>
        public event Action<SwshHatchPhase, int>? Progress;

        /// <summary>この実行で孵った数。</summary>
        public int Hatched { get; private set; }

        /// <summary>読めた文字が、どの場面の会話かを決める。</summary>
        public static SwshDialogKind Classify(string text)
        {
            // 文字認識は、字の間にすきまを入れたり、濁点を落としたり（タマゴ → タマコ）することがある。
            string t = text.Replace(" ", string.Empty).Replace("　", string.Empty);
            // 剣盾の文は「タマゴが かえって」「○○が うまれた！」の 2 行なので、どちらかが読めればよい。
            bool born = t.Contains("うまれた", StringComparison.Ordinal) ||
                        t.Contains("かえって", StringComparison.Ordinal) ||
                        t.Contains("生まれた", StringComparison.Ordinal) ||
                        t.Contains("産まれた", StringComparison.Ordinal);
            if (born)
            {
                return SwshDialogKind.Born;
            }

            return t.Contains("おや", StringComparison.Ordinal) ? SwshDialogKind.Oya : SwshDialogKind.None;
        }

        /// <summary>決めた数だけ孵すまで戻らない。止める時は cancellationToken を使う。</summary>
        public void Run(CancellationToken cancellationToken)
        {
            _log($"タマゴ {_options.EggCount} 個が孵るまで、自転車でぐるぐる走ります。");
            try
            {
                while (Hatched < _options.EggCount)
                {
                    bool alreadyBorn = RideUntilDialog(cancellationToken);
                    if (!alreadyBorn)
                    {
                        WaitUntilBorn(cancellationToken);
                    }

                    Hatched++;
                    _log($"孵りました（{Hatched}/{_options.EggCount}）: {_lastText}");
                    Progress?.Invoke(SwshHatchPhase.Born, Hatched);
                    WaitDialogGone(cancellationToken);
                }
            }
            finally
            {
                _game.Release();
            }

            _log($"タマゴ {Hatched} 個が孵りました。");
        }

        /// <summary>1. ぐるぐる走る。「おや…？」を見つけたら false、見逃して「うまれた」まで進んでいたら true を返す。</summary>
        private bool RideUntilDialog(CancellationToken cancellationToken)
        {
            Progress?.Invoke(SwshHatchPhase.Riding, Hatched);
            var clock = Stopwatch.StartNew();
            int unreadWindows = 0;
            var sinceDash = Stopwatch.StartNew();
            bool noDialog = false;
            for (int direction = 0; ; direction = (direction + 1) % CircleDirections.Length)
            {
                if (clock.Elapsed > _options.RideTimeout)
                {
                    throw new SwshHatchException(
                        $"{_options.RideTimeout.TotalMinutes:0.#} 分走っても「おや…？」が出ません。戦闘になっていないか、壁に引っかかっていないか、手持ちにタマゴがあるかを見てください。");
                }

                (byte x, byte y) = CircleDirections[direction];
                // 「おや…？」を B で送って読み逃さないよう、直前に読んだ画面に会話が無かった時だけ加速する。
                bool dash = noDialog && _options.DashInterval > TimeSpan.Zero && sinceDash.Elapsed >= _options.DashInterval;
                if (dash)
                {
                    sinceDash.Restart();
                }

                _game.TiltStick(x, y, dash);
                Sleep(_options.CircleStep, cancellationToken);

                // 文字を読む間もスティックは回し続ける（読み終わった時だけ文字が返る）。
                if (_game.TryReadDialog() is not { } dialog)
                {
                    continue;
                }

                string text = dialog.Text;
                SwshDialogKind kind = Classify(text);
                noDialog = text.Length == 0 && !dialog.WindowOpen;
                if (kind == SwshDialogKind.None)
                {
                    // 文字を読めなくても、会話の窓が続けて出ていれば「おや…？」とみなす（走っている間は A を押さないので、ほかの会話は始まらない）。
                    unreadWindows = dialog.WindowOpen ? unreadWindows + 1 : 0;
                    if (unreadWindows < UnreadWindowLimit)
                    {
                        continue;
                    }

                    _log("会話の窓が出ましたが、文字は読めませんでした。「おや…？」とみなして進みます。");
                }

                _lastText = text;
                _game.Release();
                if (kind == SwshDialogKind.Born)
                {
                    return true;
                }

                _log($"孵化が始まりました: {text}");
                return false;
            }
        }

        /// <summary>2. 「おや…？」を B で送り、演出の後の「うまれた」を待つ。</summary>
        private void WaitUntilBorn(CancellationToken cancellationToken)
        {
            Progress?.Invoke(SwshHatchPhase.Hatching, Hatched);
            var clock = Stopwatch.StartNew();
            var sincePress = new Stopwatch();
            bool open = true;
            while (clock.Elapsed < _options.HatchTimeout)
            {
                // B を送るのは「おや…？」が出ている間だけ。演出中は何も押さない。
                PressBWhileOpen(open, sincePress, cancellationToken);
                Sleep(PollInterval, cancellationToken);
                if (_game.TryReadDialog() is not { } dialog)
                {
                    continue;
                }

                string text = dialog.Text;
                if (text.Length > 0)
                {
                    _lastText = text;
                }

                SwshDialogKind kind = Classify(text);
                if (kind == SwshDialogKind.Born)
                {
                    return;
                }

                open = kind == SwshDialogKind.Oya || dialog.WindowOpen;
            }

            throw new SwshHatchException(
                $"「おや…？」の後、{_options.HatchTimeout.TotalSeconds:0} 秒待っても「うまれた」が読めませんでした（最後に読めた文字: {(_lastText.Length == 0 ? "なし" : _lastText)}）。");
        }

        /// <summary>3. 「うまれた」を B で送り、消えたままになるのを待つ。</summary>
        private void WaitDialogGone(CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            var sincePress = new Stopwatch();
            var gone = new Stopwatch();
            bool open = true;
            while (clock.Elapsed < _options.HatchTimeout)
            {
                PressBWhileOpen(open, sincePress, cancellationToken);
                Sleep(PollInterval, cancellationToken);
                if (_game.TryReadDialog() is { } dialog)
                {
                    SwshDialogKind kind = Classify(dialog.Text);
                    if (kind == SwshDialogKind.Oya)
                    {
                        // 次のタマゴがすぐに孵り始めた。
                        return;
                    }

                    open = kind == SwshDialogKind.Born;
                    if (open)
                    {
                        gone.Reset();
                    }
                    else
                    {
                        gone.Start();
                    }
                }

                if (gone.Elapsed >= _options.DialogGone)
                {
                    return;
                }
            }

            throw new SwshHatchException("「うまれた」の会話が消えません。B で送れているか（Pad の接続）を見てください。");
        }

        /// <summary>文字の読めない会話の窓が、この回数続いたら「おや…？」とみなす。</summary>
        private const int UnreadWindowLimit = 3;

        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

        private void PressBWhileOpen(bool open, Stopwatch sincePress, CancellationToken cancellationToken)
        {
            if (!open || (sincePress.IsRunning && sincePress.Elapsed < _options.PressInterval))
            {
                return;
            }

            _game.PressB(cancellationToken);
            sincePress.Restart();
        }

        private static void Sleep(TimeSpan time, CancellationToken cancellationToken)
        {
            cancellationToken.WaitHandle.WaitOne(time);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
