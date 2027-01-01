using System.Diagnostics;
using AutoGameApprication.Automation;
using AutoGameApprication.Controller;
using OpenCvSharp;

namespace AutoGameApprication.Navigation
{
    /// <summary>
    /// キャラクター移動の実行。
    /// ・FlyTo: マップを開き、そらをとぶアイコンへ順にカーソルを合わせ、合ったときに目的地の画像と照合して、
    ///   一致したら「そらをとぶ」で向かう（MapNavigator）。地図（ScanMap で作る）があれば目的地に近いアイコンから確かめる。
    ///   地図画像（map_clickable.png）から選んだ目的地は、今の画面を地図画像と重ねて位置を調べ、
    ///   目的地のエリアへ向かってからアイコンにカーソルを合わせる。
    /// ・ScanMap: マップ全体を動かして、そらをとぶアイコンの位置を記録した地図を作る。
    /// ・PlayRoute: 記録したルートを再生する。チェックポイントでは画面を確かめ、違えば止める。
    /// ・GoTo: FlyTo の後に、目的地に設定された「着いた後のルート」を再生する。
    ///
    /// 呼び出しはバックグラウンドのスレッドから行う（終わるまで戻らない）。
    /// コントローラーは呼び出す側で自動操作モード（EnterAutomaticMode）にしておく。
    /// 自動孵化の状態遷移からも、このクラスをそのまま呼べるようにしている。
    /// </summary>
    public sealed partial class NavigationRunner
    {
        private SwitchController _controller;
        private readonly LatestFrameCopier _copyLatestFrame;
        private readonly IVisionAnalyzer? _analyzer;
        private readonly NavigationSettings _settings;
        private readonly GameControllerProfile? _profile;
        private readonly Action<string> _log;
        private long _lastFrameNumber;
        private List<MapIconTemplate>? _iconTemplates;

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
            if (Map.NearbyNudgeMilliseconds > 0 && WindowsOcrLabelReader.Shared.IsAvailable)
            {
                // 目的地のすぐ近くでは、縮尺を変える前に少しだけカーソルを動かして札を読むほうが確か（町のすぐ外のピクニックの場所など）。
                OpenMap(cancellationToken);
                _log($"マップを開いたまま、近くに「{destination.Name}」の札が出ないか確かめます。");
                if (CreateNavigator().TryNearbyLabel(destination.Name, Map.NearbyNudgeMilliseconds, cancellationToken))
                {
                    ConfirmFly(destination.Name, cancellationToken);
                    return;
                }
            }

            if (UsableAtlas() is { } namedAtlas && namedAtlas.FindNamed(destination.Name) is { } namedIcon)
            {
                // 地図作成で札の名前を読んだ地図があれば、それを使う（左上を原点にした座標で向かい、札で確かめる）。
                _log($"「{destination.Name}」へ向かいます（地図の {namedIcon}）。");
                OpenMapAndZoom(cancellationToken);
                CreateNavigator().AlignByAtlasName(namedAtlas, destination.Name, cancellationToken);
                ConfirmFly(destination.Name, cancellationToken);
                return;
            }

            if (!destination.HasReferencePosition &&
                MapReference.GetShared(out _) is { } guessReference &&
                guessReference.GuessPosition(destination.Name) is { } guess)
            {
                // 古いやり方（今のマップ画面で登録）の目的地でも、名前が町やエリアの名前なら地図画像で位置を決めて向かう。
                _log($"「{destination.Name}」は地図画像の位置が未登録なので、{guess.Area} の ({guess.Position.X:F0}, {guess.Position.Y:F0}) として向かいます。" +
                     "ずれるときは「地図画像から選ぶ…」で登録し直してください。");
                destination = new MapDestination
                {
                    Name = destination.Name,
                    // 古い登録の画像は縮尺が違うことがあるので照合には使わない。
                    ReferenceX = guess.Position.X,
                    ReferenceY = guess.Position.Y,
                    Area = guess.Area,
                    RouteAfterArrival = destination.RouteAfterArrival
                };
            }

            if (destination.HasReferencePosition)
            {
                // 地図画像（map_clickable.png）で選んだ目的地: エリアへ向かってから、目的地のアイコンにカーソルを合わせる。
                MapReference reference = MapReference.GetShared(out string? error)
                    ?? throw new NavigationException($"地図画像を読み込めません: {error}");
                using Mat? registered = destination.TemplatePng.Length > 0 ? NavigationImages.DecodeGrayPng(destination.TemplatePng) : null;
                _log($"「{destination.Name}」（{destination.Area ?? "エリア不明"}）へ向かいます。");
                OpenMapAndZoom(cancellationToken);
                CreateNavigator().AlignToReference(reference, destination, registered, cancellationToken);
            }
            else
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
                OpenMapAndZoom(cancellationToken);

                MapAtlas? atlas = UsableAtlas();
                CreateNavigator().AlignToDestination(destination, template, atlas, cancellationToken);
            }

            ConfirmFly(destination.Name, cancellationToken);
        }

        /// <summary>
        /// すぐ近くにある場所（name の札）へ飛ぶ。札が出た時だけ決定するので、離れた所では飛ばずに止まる。
        /// </summary>
        public void FlyToNearby(string name, CancellationToken cancellationToken)
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                // 開いた直後は、主人公の位置が画面の真ん中に来る。
                OpenMap(cancellationToken);
                if (CreateNavigator().TryNearbyLabel(name, Math.Max(50, Map.NearbyNudgeMilliseconds), cancellationToken, diagonal: true))
                {
                    ConfirmFly(name, cancellationToken);
                    return;
                }

                Press(SwitchButton.B, 100, 1500, cancellationToken);
            }

            throw new NavigationException($"近くに「{name}」の札が見つかりません。主人公を「{name}」に立たせてから始めてください。");
        }

        /// <summary>
        /// マップを開き、全体図でプレイヤーのアイコンを探して、地図画像での現在地とエリアを返す。
        /// マップは開いたまま（縮尺は元に戻す）。分からなければ null。
        /// </summary>
        public (Point2d Position, string? Area)? LocatePlayer(CancellationToken cancellationToken)
        {
            MapReference? reference = MapReference.GetShared(out string? error);
            if (reference is null)
            {
                _log($"地図画像を読み込めないので、現在地は調べません: {error}");
                return null;
            }

            OpenMapAndZoom(cancellationToken);
            Point2d? player = CreateNavigator().LocatePlayer(reference, cancellationToken);
            return player is Point2d position ? (position, reference.AreaAt(position.X, position.Y)) : null;
        }

        /// <summary>町の名前から、地図画像での位置（町のポケモンセンターなど）を見積もる。分からなければ null。</summary>
        public static Point2d? TownPosition(string name) =>
            MapReference.GetShared(out _)?.GuessPosition(name.Trim())?.Position;

        /// <summary>目的地の名前（町の名前など）が地図画像のどのエリアか。分からなければ null。</summary>
        public static string? AreaOf(string name)
        {
            if (MapReference.GetShared(out _) is not { } reference)
            {
                return null;
            }

            string area = reference.ResolveArea(name.Trim());
            return reference.AreaNames.Contains(area) ? area : null;
        }

        /// <summary>カーソルを合わせた後、そらをとぶを決定して着くのを待つ。</summary>
        private void ConfirmFly(string destinationName, CancellationToken cancellationToken)
        {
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
            _log($"「{destinationName}」に着きました。");
        }

        /// <summary>
        /// マップを開いて縮尺をそろえ、左上から順に動かして、そらをとぶアイコンをすべて記録した地図を作る。
        /// 終わったらマップを閉じる。作った地図は呼び出し側で設定（NavigationSettings.Atlas）に入れる。
        /// </summary>
        public MapAtlas ScanMap(string zoomSequence, CancellationToken cancellationToken)
        {
            _log("地図を作ります（マップ全体を動かして、そらをとぶアイコンを記録します）。");
            OpenMapAndZoom(cancellationToken);
            MapNavigator navigator = CreateNavigator();
            MapAtlas atlas = navigator.Scan(zoomSequence, cancellationToken);
            if (WindowsOcrLabelReader.Shared.IsAvailable)
            {
                _log("続けて、地図のアイコンに順にカーソルを合わせて札の名前を読みます。");
                try
                {
                    navigator.NameAtlasIcons(atlas, cancellationToken);
                }
                catch (NavigationException exception)
                {
                    _log($"札の名前を読む途中で止まりました: {exception.Message}（「札の名前を読む」でやり直せます）");
                }
            }
            else
            {
                _log("文字認識が使えないので、札の名前は読みません。");
            }

            Press(SwitchButton.B, 100, 800, cancellationToken);
            return atlas;
        }

        /// <summary>今の地図のアイコンに順にカーソルを合わせ、札の名前を読み直す（名前の無いものだけにもできる）。</summary>
        public int NameAtlas(MapAtlas atlas, bool onlyMissing, CancellationToken cancellationToken)
        {
            OpenMapAndZoom(cancellationToken);
            int named = CreateNavigator().NameAtlasIcons(atlas, cancellationToken, onlyMissing);
            Press(SwitchButton.B, 100, 800, cancellationToken);
            return named;
        }

        /// <summary>縮尺そろえが地図を作ったときと同じなら地図を返す。違えば使わない。</summary>
        private MapAtlas? UsableAtlas()
        {
            MapAtlas? atlas = _settings.Atlas;
            if (atlas is null)
            {
                return null;
            }

            string zoom = MapNavigationOptions.FormatButtonSequence(Map.ZoomSequence);
            if (!string.Equals(atlas.ZoomSequence, zoom, StringComparison.OrdinalIgnoreCase))
            {
                _log($"地図を作ったときの縮尺そろえ（{atlas.ZoomSequence}）と今の設定（{zoom}）が違うので、地図は使いません。");
                return null;
            }

            return atlas;
        }

        /// <summary>Debug の手動地図作成用: マップを開いて縮尺をそろえる。</summary>
        public void PrepareMap(CancellationToken cancellationToken) => OpenMapAndZoom(cancellationToken);

        /// <summary>
        /// 今の画面がマップでなければマップを開き、どちらの場合も縮尺をそろえる（左から 2 番目など）。開いたら true。
        /// 画面判定テンプレートが無いとマップかどうか確かめられないので、開かずに縮尺だけそろえる。
        /// </summary>
        public bool EnsureMapOpen(CancellationToken cancellationToken)
        {
            bool opened = false;
            if (_analyzer is null)
            {
                _log("画面判定テンプレートが無いため、マップ画面かどうか確かめずに進めます。");
            }
            else if (CurrentScreen(cancellationToken) != GameScreen.Map)
            {
                _log("マップ画面ではないので、マップを開きます。");
                OpenMap(cancellationToken);
                opened = true;
            }

            ApplyZoom(cancellationToken);
            return opened;
        }

        /// <summary>Debug の手動地図作成用: 操作を続けて使う MapNavigator を作る。</summary>
        public MapNavigator CreateNavigatorForDebug() => CreateNavigator();

        /// <summary>COM を開き直したときなど、新しいコントローラーに差し替える（地図の位置などはそのまま）。</summary>
        public void UseController(SwitchController controller) => _controller = controller;

        private MapLearning? _learning;
        private MapCursorTemplate? _cursorTemplate;
        private List<MapIconTemplate>? _lockTemplates;

        private MapNavigator CreateNavigator()
        {
            _iconTemplates ??= MapIconTemplate.LoadDefault();
            _learning ??= MapLearning.Load(MapLearning.DefaultPath);
            _cursorTemplate ??= MapCursorTemplate.LoadDefault();
            if (Map.CursorX <= 0 || Map.CursorY <= 0 || Map.CursorX >= NavigationImages.BaseWidth || Map.CursorY >= NavigationImages.BaseHeight)
            {
                // 古いプロジェクトなどで 0 になっていると、カーソルを探す場所も座標もずれるので、画面の真ん中に戻す。
                _log($"マップのカーソル位置の設定が ({Map.CursorX}, {Map.CursorY}) になっていたので、画面の真ん中 (640, 360) に直します。");
                Map.CursorX = 640;
                Map.CursorY = 360;
            }

            _lockTemplates ??= MapIconTemplate.LoadDefault(allLockIcons: true);
            return new MapNavigator(new ControllerAdapter(this), Map, _iconTemplates, _log, WindowsOcrLabelReader.Shared, _learning, _cursorTemplate)
            {
                LockIcons = _lockTemplates
            };
        }

        private void OpenMapAndZoom(CancellationToken cancellationToken)
        {
            OpenMap(cancellationToken);
            ApplyZoom(cancellationToken);
        }

        /// <summary>
        /// マップの縮尺をそろえる（設定の縮尺そろえ。空なら ZL*4, ZR で左から 2 番目）。
        /// 一番縮小（全体図）してから拡大するので、今どの縮尺でも同じ縮尺になる。
        /// </summary>
        public void ApplyZoom(CancellationToken cancellationToken)
        {
            List<TimedButton> zoom = Map.EffectiveZoomSequence;
            _log($"マップの縮尺をそろえます（{MapNavigationOptions.FormatButtonSequence(zoom)}）。");
            foreach (TimedButton button in zoom)
            {
                Press(button.Button, button.PressMilliseconds, button.WaitAfterMilliseconds, cancellationToken);
            }

            Sleep(300, cancellationToken);
        }

        /// <summary>MapNavigator からコントローラーと映像を使うための橋渡し。</summary>
        private sealed class ControllerAdapter : IMapController
        {
            private readonly NavigationRunner _runner;

            public ControllerAdapter(NavigationRunner runner)
            {
                _runner = runner;
            }

            public void SetLeftStick(byte x, byte y) => _runner._controller.SendAutomaticReport(0, leftX: x, leftY: y);

            public void Release() => _runner._controller.ReleaseAutomaticInputs();

            public void Wait(int milliseconds, CancellationToken cancellationToken) => Sleep(milliseconds, cancellationToken);

            public long NowMilliseconds => (long)System.Diagnostics.Stopwatch.GetElapsedTime(0).TotalMilliseconds;

            public Mat CaptureFrame(CancellationToken cancellationToken) => _runner.WaitFrame(cancellationToken);

            public void Press(SwitchButton button, int pressMilliseconds, int waitAfterMilliseconds, CancellationToken cancellationToken) =>
                _runner.Press(button, pressMilliseconds, waitAfterMilliseconds, cancellationToken);
        }

        /// <summary>マップを開く（もう開いていれば何もしない）。開いた直後は主人公が画面の真ん中に来る。</summary>
        public void OpenMapView(CancellationToken cancellationToken) => OpenMap(cancellationToken);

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

            for (bool retried = false; ; retried = true)
            {
                Press(mapButton, 100, 300, cancellationToken);
                try
                {
                    WaitUntil(screen => screen == GameScreen.Map, TimeSpan.FromMilliseconds(Map.OpenMapTimeoutMilliseconds), cancellationToken,
                        $"{mapButton.ToDisplayName()} を押してもマップ画面になりません。フィールドにいるか確認してください。");
                    break;
                }
                catch (NavigationException) when (!retried && IsAskingToReturnToLedge(cancellationToken))
                {
                    _log("段差を降りた後の「落ちる前の地点まで戻りますか？」が出たので、戻ってからマップを開きます。");
                    // 文を送って「はい」を選ぶ（はじめから「はい」に合っている）。
                    Press(SwitchButton.A, 100, 1000, cancellationToken);
                    Press(SwitchButton.A, 100, 5000, cancellationToken);
                }
            }

            Sleep(400, cancellationToken);
        }

        /// <summary>段差を降りた後は、Y がマップではなく「上までもどる」になり、この確認が出る。</summary>
        private bool IsAskingToReturnToLedge(CancellationToken cancellationToken)
        {
            if (!WindowsOcrLabelReader.Shared.IsAvailable)
            {
                return false;
            }

            using Mat frame = WaitFrame(cancellationToken);
            using var screen = new Mat();
            Cv2.Resize(frame, screen, new Size(1280, 720), 0, 0, InterpolationFlags.Area);
            string text = string.Concat(WindowsOcrLabelReader.Shared.Read(screen, new Rect(350, 530, 600, 120)).Select(label => label.Text)).Replace(" ", string.Empty);
            return text.Contains("落ちる前", StringComparison.Ordinal) || text.Contains("戻りますか", StringComparison.Ordinal);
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
