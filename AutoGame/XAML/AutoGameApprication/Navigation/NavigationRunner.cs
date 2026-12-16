using System.Diagnostics;
using AutoGameApprication.Automation;
using AutoGameApprication.Controller;
using OpenCvSharp;

namespace AutoGameApprication.Navigation
{
    /// <summary>移動が予定どおりに進まなかったとき（目的地が見つからない、チェックポイントの画面にならない等）。</summary>
    public sealed class NavigationException : Exception
    {
        public NavigationException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// キャラクター移動の実行。
    /// ・FlyTo: マップを開き、登録した目的地の画像を探してカーソルを合わせ、「そらをとぶ」で向かう。
    /// ・PlayRoute: 記録したルートを再生する。チェックポイントでは画面を確かめ、違えば止める。
    /// ・GoTo: FlyTo の後に、目的地に設定された「着いた後のルート」を再生する。
    ///
    /// 呼び出しはバックグラウンドのスレッドから行う（終わるまで戻らない）。
    /// コントローラーは呼び出す側で自動操作モード（EnterAutomaticMode）にしておく。
    /// 自動孵化の状態遷移からも、このクラスをそのまま呼べるようにしている。
    /// </summary>
    public sealed class NavigationRunner
    {
        private readonly SwitchController _controller;
        private readonly LatestFrameCopier _copyLatestFrame;
        private readonly IVisionAnalyzer? _analyzer;
        private readonly NavigationSettings _settings;
        private readonly GameControllerProfile? _profile;
        private readonly Action<string> _log;
        private long _lastFrameNumber;

        public NavigationRunner(
            SwitchController controller,
            LatestFrameCopier copyLatestFrame,
            IVisionAnalyzer? analyzer,
            NavigationSettings settings,
            GameControllerProfile? profile,
            Action<string> log)
        {
            _controller = controller;
            _copyLatestFrame = copyLatestFrame;
            _analyzer = analyzer;
            _settings = settings;
            _profile = profile;
            _log = log;
        }

        private MapNavigationOptions Map => _settings.Map;

        /// <summary>目的地へ飛び、着いた後のルートがあれば続けて再生する。</summary>
        public void GoTo(MapDestination destination, CancellationToken cancellationToken)
        {
            FlyTo(destination, cancellationToken);
            if (string.IsNullOrWhiteSpace(destination.RouteAfterArrival))
            {
                return;
            }

            MovementRoute route = _settings.FindRoute(destination.RouteAfterArrival)
                ?? throw new NavigationException($"着いた後のルート「{destination.RouteAfterArrival}」がありません。");
            PlayRoute(route, cancellationToken);
        }

        // ------------------------------------------------------------------
        // そらをとぶ
        // ------------------------------------------------------------------

        public void FlyTo(MapDestination destination, CancellationToken cancellationToken)
        {
            if (destination.TemplatePng.Length == 0)
            {
                throw new NavigationException($"目的地「{destination.Name}」の画像がありません。登録し直してください。");
            }

            using Mat template = NavigationImages.DecodeGrayPng(destination.TemplatePng);
            if (template.Empty())
            {
                throw new NavigationException($"目的地「{destination.Name}」の画像を読み込めません。登録し直してください。");
            }

            _log($"「{destination.Name}」へ向かいます。");
            OpenMap(cancellationToken);
            foreach (TimedButton button in Map.ZoomSequence)
            {
                Press(button.Button, button.PressMilliseconds, button.WaitAfterMilliseconds, cancellationToken);
            }

            MoveCursorTo(template, destination.Name, cancellationToken);

            _log("カーソルを合わせました。そらをとぶを決定します。");
            foreach (TimedButton button in Map.ConfirmSequence)
            {
                Press(button.Button, button.PressMilliseconds, button.WaitAfterMilliseconds, cancellationToken);
            }

            if (_analyzer is not null)
            {
                WaitUntil(screen => screen != GameScreen.Map, TimeSpan.FromSeconds(10), cancellationToken,
                    "そらをとぶの決定後もマップ画面のままです。目的地が「そらをとぶ」できる場所か確認してください。");
            }

            Sleep(Map.ArrivalWaitMilliseconds, cancellationToken);
            _log($"「{destination.Name}」に着きました。");
        }

        private void OpenMap(CancellationToken cancellationToken)
        {
            SwitchButton mapButton = Map.OpenMapButton ?? _profile?.FindButton("Map") ?? SwitchButton.Y;
            if (_analyzer is null)
            {
                _log("画面判定テンプレートが無いため、マップ画面の確認をせずに進めます。");
                Press(mapButton, 100, 1500, cancellationToken);
                return;
            }

            if (CurrentScreen(cancellationToken) == GameScreen.Map)
            {
                return;
            }

            Press(mapButton, 100, 300, cancellationToken);
            WaitUntil(screen => screen == GameScreen.Map, TimeSpan.FromMilliseconds(Map.OpenMapTimeoutMilliseconds), cancellationToken,
                $"{mapButton.ToDisplayName()} を押してもマップ画面になりません。フィールドにいるか確認してください。");
            Sleep(400, cancellationToken);
        }

        /// <summary>
        /// 目的地の画像を画面から探し、カーソル位置との差の方向へ左スティックを短く倒す、を繰り返す。
        /// スティックを倒す時間は、実際に動いた量から少しずつ合わせる（マップの動く速さが分からなくても合うように）。
        /// </summary>
        private void MoveCursorTo(Mat template, string name, CancellationToken cancellationToken)
        {
            double millisecondsPerPixel = 2.0;
            double bestDistance = double.MaxValue;
            int sinceImproved = 0;
            double? previousDistance = null;
            int previousPulse = 0;
            int misses = 0;
            for (int iteration = 0; iteration < Map.MaxIterations; iteration++)
            {
                (Point2d center, double score) = Locate(template, cancellationToken);
                if (score < Map.MatchThreshold)
                {
                    if (iteration == 0 && Search(template, name, cancellationToken) is { } found)
                    {
                        (center, score) = found;
                    }
                    else if (iteration > 0 && ++misses < 3)
                    {
                        // カーソルが目的地に吸い付いた瞬間などに一時的に見失うことがあるので、少し待って見直す。
                        Sleep(Map.SettleMilliseconds, cancellationToken);
                        continue;
                    }
                    else
                    {
                        throw new NavigationException(
                            $"マップ上に「{name}」が見つかりません（一致度 {score:F2} < {Map.MatchThreshold:F2}）。" +
                            "登録したときと同じ縮尺になっているか確かめるか、目的地を登録し直してください。");
                    }
                }

                misses = 0;
                double dx = center.X - Map.CursorX;
                double dy = center.Y - Map.CursorY;
                double distance = Math.Sqrt(dx * dx + dy * dy);
                if (distance <= Map.Tolerance)
                {
                    _log($"目的地に合いました（ずれ {distance:F0}px, 一致度 {score:F2}）。");
                    return;
                }

                // 前回のパルスで実際に縮んだ距離から、1px 動かすのに必要な時間を見直す。
                if (previousDistance is double previous)
                {
                    double moved = previous - distance;
                    if (moved > 2)
                    {
                        double observed = previousPulse / moved;
                        millisecondsPerPixel = Math.Clamp(millisecondsPerPixel * 0.5 + observed * 0.5, 0.2, 20);
                    }
                    else if (moved < 0)
                    {
                        // 行き過ぎた（または逆に動いた）ので弱める。
                        millisecondsPerPixel = Math.Max(0.2, millisecondsPerPixel * 0.6);
                    }
                }

                if (distance < bestDistance - 1)
                {
                    bestDistance = distance;
                    sinceImproved = 0;
                }
                else if (++sinceImproved >= 8)
                {
                    throw new NavigationException(
                        $"カーソルが「{name}」に近づきません（残り {distance:F0}px）。マップのカーソル位置の設定を確認してください。");
                }

                // 近いときはスティックを半分だけ倒して行き過ぎを防ぐ。
                double strength = distance > 80 ? 1.0 : 0.5;
                double scale = strength * 127 / distance;
                byte leftX = (byte)Math.Clamp(Math.Round(128 + dx * scale), 0, 255);
                byte leftY = (byte)Math.Clamp(Math.Round(128 + dy * scale), 0, 255);
                int pulse = (int)Math.Clamp(distance * millisecondsPerPixel * (strength < 1 ? 1.6 : 0.8), 30, 600);

                _controller.SendAutomaticReport(0, leftX: leftX, leftY: leftY);
                try
                {
                    Sleep(pulse, cancellationToken);
                }
                finally
                {
                    _controller.ReleaseAutomaticInputs();
                }

                Sleep(Map.SettleMilliseconds, cancellationToken);
                previousDistance = distance;
                previousPulse = pulse;
            }

            throw new NavigationException($"{Map.MaxIterations} 回動かしても「{name}」にカーソルが合いませんでした。");
        }

        private (Point2d Center, double Score) Locate(Mat template, CancellationToken cancellationToken)
        {
            using Mat frame = WaitFrame(cancellationToken);
            using Mat gray = NavigationImages.ToBaseGray(frame);
            var area = new Rect(Map.SearchX, Map.SearchY, Map.SearchWidth, Map.SearchHeight);
            return NavigationImages.FindTemplate(gray, template, Map.CursorHoleSize, Map.LabelMaskHeight, area);
        }

        /// <summary>
        /// 目的地が今の画面に無いとき、右・下・左・左・上・上・右・右・右… と渦巻き状にマップを動かして探す。
        /// 見つかればその位置、見つからなければ null。
        /// </summary>
        private (Point2d Center, double Score)? Search(Mat template, string name, CancellationToken cancellationToken)
        {
            if (Map.SearchPulses <= 0)
            {
                return null;
            }

            _log($"「{name}」が画面内に無いので、マップを動かして探します。");
            (int X, int Y)[] directions = { (1, 0), (0, 1), (-1, 0), (0, -1) };
            int pulses = 0;
            for (int leg = 0; pulses < Map.SearchPulses; leg++)
            {
                (int dx, int dy) = directions[leg % 4];
                int length = leg / 2 + 1;
                for (int i = 0; i < length && pulses < Map.SearchPulses; i++, pulses++)
                {
                    byte leftX = (byte)(128 + dx * 127);
                    byte leftY = (byte)(128 + dy * 127);
                    _controller.SendAutomaticReport(0, leftX: leftX, leftY: leftY);
                    try
                    {
                        Sleep(Map.SearchPulseMilliseconds, cancellationToken);
                    }
                    finally
                    {
                        _controller.ReleaseAutomaticInputs();
                    }

                    Sleep(Map.SettleMilliseconds, cancellationToken);
                    (Point2d center, double score) = Locate(template, cancellationToken);
                    if (score >= Map.MatchThreshold)
                    {
                        _log($"「{name}」が見つかりました（一致度 {score:F2}）。");
                        return (center, score);
                    }
                }
            }

            return null;
        }

        // ------------------------------------------------------------------
        // ルート再生
        // ------------------------------------------------------------------

        public void PlayRoute(MovementRoute route, CancellationToken cancellationToken)
        {
            _log($"ルート「{route.Name}」を再生します（{route.Steps.Count}ステップ）。");
            var clock = Stopwatch.StartNew();
            long inputEnd = 0;
            for (int index = 0; index < route.Steps.Count; index++)
            {
                RouteStep step = route.Steps[index];
                cancellationToken.ThrowIfCancellationRequested();
                switch (step.Kind)
                {
                    case RouteStepKind.Input:
                        _controller.SendAutomaticReport(step.Buttons, step.Hat, step.LeftX, step.LeftY, step.RightX, step.RightY);
                        // 入力が続く間は、記録した時刻の合計に合わせて待つ（1 ステップ毎の誤差が積み重ならないように）。
                        inputEnd += step.DurationMilliseconds;
                        long remaining = inputEnd - clock.ElapsedMilliseconds;
                        if (remaining > 0)
                        {
                            Sleep((int)remaining, cancellationToken);
                        }

                        break;

                    case RouteStepKind.WaitScreen:
                        _controller.ReleaseAutomaticInputs();
                        _log($"[{index + 1}/{route.Steps.Count}] {step.Describe()}");
                        WaitUntil(screen => screen == step.Screen, TimeSpan.FromMilliseconds(step.TimeoutMilliseconds), cancellationToken,
                            $"ルート「{route.Name}」の {index + 1} 番目: 画面が {step.Screen} になりませんでした。");
                        clock.Restart();
                        inputEnd = 0;
                        break;

                    case RouteStepKind.WaitImage:
                        _controller.ReleaseAutomaticInputs();
                        _log($"[{index + 1}/{route.Steps.Count}] {step.Describe()}");
                        WaitImage(step, route.Name, index, cancellationToken);
                        clock.Restart();
                        inputEnd = 0;
                        break;
                }
            }

            _controller.ReleaseAutomaticInputs();
            _log($"ルート「{route.Name}」の再生が終わりました。");
        }

        private void WaitImage(RouteStep step, string routeName, int index, CancellationToken cancellationToken)
        {
            if (step.ImagePng is not { Length: > 0 } png)
            {
                throw new NavigationException($"ルート「{routeName}」の {index + 1} 番目: チェックポイントの画像がありません。");
            }

            using Mat checkpoint = NavigationImages.DecodeGrayPng(png);
            var clock = Stopwatch.StartNew();
            double best = 0;
            while (clock.ElapsedMilliseconds < step.TimeoutMilliseconds)
            {
                using Mat frame = WaitFrame(cancellationToken);
                using Mat current = NavigationImages.ToCheckpointImage(frame);
                double score = NavigationImages.CompareCheckpoint(checkpoint, current);
                best = Math.Max(best, score);
                if (score >= step.Threshold)
                {
                    _log($"チェックポイント OK（一致度 {score:F2}）。");
                    return;
                }

                Sleep(100, cancellationToken);
            }

            throw new NavigationException(
                $"ルート「{routeName}」の {index + 1} 番目: 記録時の画面になりませんでした（最高一致度 {best:F2} < {step.Threshold:F2}）。");
        }

        // ------------------------------------------------------------------
        // 共通
        // ------------------------------------------------------------------

        private void Press(SwitchButton button, int pressMilliseconds, int waitAfterMilliseconds, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (button.IsStick())
            {
                throw new NavigationException($"{button.ToDisplayName()} はボタンとして押せません。");
            }

            _controller.SendAutomaticReport(button.ToMask(), button.ToHat());
            try
            {
                Sleep(pressMilliseconds, cancellationToken);
            }
            finally
            {
                _controller.ReleaseAutomaticInputs();
            }

            Sleep(waitAfterMilliseconds, cancellationToken);
        }

        private GameScreen CurrentScreen(CancellationToken cancellationToken)
        {
            if (_analyzer is null)
            {
                return GameScreen.Unknown;
            }

            Mat frame = WaitFrame(cancellationToken);
            using var packet = new FramePacket(frame, DateTimeOffset.UtcNow);
            return _analyzer.Analyze(packet, cancellationToken).Screen;
        }

        private void WaitUntil(Func<GameScreen, bool> condition, TimeSpan timeout, CancellationToken cancellationToken, string failure)
        {
            var clock = Stopwatch.StartNew();
            GameScreen last = GameScreen.Unknown;
            while (clock.Elapsed < timeout)
            {
                last = CurrentScreen(cancellationToken);
                if (condition(last))
                {
                    return;
                }

                Sleep(100, cancellationToken);
            }

            throw new NavigationException($"{failure}（最後の画面判定: {last}）");
        }

        /// <summary>新しいフレームが来るまで待って返す（呼び出し側で Dispose する）。</summary>
        private Mat WaitFrame(CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 3000)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_copyLatestFrame(ref _lastFrameNumber, out Mat? frame) && frame is not null)
                {
                    return frame;
                }

                Sleep(15, cancellationToken);
            }

            throw new NavigationException("映像が届きません。キャプチャボードの接続を確認してください。");
        }

        private static void Sleep(int milliseconds, CancellationToken cancellationToken)
        {
            if (milliseconds > 0)
            {
                cancellationToken.WaitHandle.WaitOne(milliseconds);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// コントローラーを自動操作モードにして action を実行し、最後に必ず入力を離して Manual に戻す。
        /// 移動画面から単独で動かすとき用（AUTO の実行中は ControllerService がモードを管理する）。
        /// </summary>
        public static void RunWithAutomaticMode(SwitchController controller, Action action)
        {
            controller.EnterAutomaticMode();
            try
            {
                action();
            }
            finally
            {
                try
                {
                    controller.ReleaseAutomaticInputs();
                }
                finally
                {
                    controller.ExitAutomaticMode();
                }
            }
        }
    }
}
