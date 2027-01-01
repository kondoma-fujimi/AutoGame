using OpenCvSharp;

namespace AutoGameApprication.Navigation
{
    /// <summary>マップ画面での入力と画面取得。実機では NavigationRunner が、確認ツールではシミュレーターが実装する。</summary>
    public interface IMapController
    {
        /// <summary>左スティックを倒したままにする（0x80 が中央）。</summary>
        void SetLeftStick(byte x, byte y);

        /// <summary>すべての入力を離す。</summary>
        void Release();

        void Wait(int milliseconds, CancellationToken cancellationToken);

        /// <summary>今の時刻（ms、待ち時間を測るためだけに使う。確認ツールでは仮想時間）。</summary>
        long NowMilliseconds { get; }

        /// <summary>新しい画面を 1 枚取る（呼び出し側で Dispose する）。</summary>
        Mat CaptureFrame(CancellationToken cancellationToken);

        /// <summary>ボタンを押して離し、waitAfterMilliseconds 待つ（マップの拡大・縮小に使う）。</summary>
        void Press(AutoGameApprication.Controller.SwitchButton button, int pressMilliseconds, int waitAfterMilliseconds, CancellationToken cancellationToken);
    }

    /// <summary>
    /// マップ画面（開いて縮尺をそろえた後）での操作。
    /// ・Scan: マップの左上から右・下へ順に動かして、そらをとぶアイコンをすべて記録し、地図（MapAtlas）を作る。
    /// ・AlignToDestination: 候補のアイコンへ順にカーソルを合わせ、合ったときにはじめて目的地の画像と照合する。
    ///   一致しなければ次の候補へ進む。
    ///
    /// 位置は「地図座標 = 画面座標 + View」で管理する。View はスティックを倒すたびに
    /// マップの絵が動いた量（位相限定相関）で更新し、アイコンが見えたらその位置で合わせ直す。
    /// </summary>
    public sealed partial class MapNavigator
    {
        // スティックを倒してもこれより動かなければ、マップの端に着いたとみなす（1 回に動かそうとした量に対する割合）。
        private const double EdgeRatio = 0.2;
        private const double SnapRadius = 26;

        // 走査中、前に記録したアイコンとこの距離以内に見えたら同じアイコンとみなして位置を合わせ直す。
        private const double AnchorDistance = 80;

        private readonly IMapController _io;
        private readonly MapNavigationOptions _options;
        private readonly IReadOnlyList<MapIconTemplate> _icons;
        private readonly Action<string> _log;

        // スティックを全部倒したとき・半分倒したときに、1px 動かすのにかかる時間（実際に動いた量から合わせる）。
        private double _fullMsPerPixel = 2.0;
        private double _halfMsPerPixel = 4.0;
        private bool _fullCalibrated;
        private bool _halfCalibrated;

        private Point2d _view;

        // カーソル合わせの途中で、地図の縮小画像と重ねて View を直すのに使う（地図が無ければ null）。
        private Mat? _overview;
        private int _overviewScale = 4;

        // 地図画像（map_clickable.png）を使うときの地図画像と倍率。地図座標 = 地図画像の座標 × _referenceScale。
        private MapReference? _reference;
        private double _referenceScale = 4.4;

        // マップ画面の文字（エリア名・町の名前）を読むもの。無ければ文字では確かめない。
        private readonly IMapLabelReader? _labels;
        private readonly HashSet<string> _confirmedLabels = new();

        // 原点合わせの後の操作の記録（覚えた道順にする）。記録しないときは null。
        private List<MapStep>? _recording;

        // 手動の地図作成（Debug）で使う、今の画面。
        private Frame? _manualFrame;

        // 仕上げの縮尺（ReferenceFinalZoom の後）にいるか。
        private bool _atFinalZoom;

        // カーソルの見本（MapIcons/cursol.png）。あれば画面でカーソルの本当の位置を探す。
        private readonly MapCursorTemplate? _cursorTemplate;

        // 画面で見つけたカーソルの位置（見つからなければ設定の CursorX, CursorY）。
        private Point2d? _cursorFound;

        // 覚えたこと（確かめた地点・スティックの速さ・画面が止まるまでの時間・倍率）。無ければ覚えない。
        private readonly MapLearning? _learning;

        // スティックを離してから画面が止まるまでの時間（ms）。測るたびになじませる。0 はまだ測っていない。
        private double _settleMilliseconds;
        private int _settleSamples;
        private bool _stillWarned;

        public MapNavigator(
            IMapController io, MapNavigationOptions options, IReadOnlyList<MapIconTemplate> icons, Action<string> log,
            IMapLabelReader? labels = null, MapLearning? learning = null, MapCursorTemplate? cursorTemplate = null)
        {
            _labels = labels is { IsAvailable: true } ? labels : null;
            _learning = learning;
            _cursorTemplate = cursorTemplate;
            _io = io;
            _options = options;
            _icons = icons;
            _log = log;
        }

        /// <summary>今の View（地図座標 = 画面座標 + View）。確認ツール用。</summary>
        public Point2d View => _view;

        private Rect ShiftArea => new(_options.ShiftX, _options.ShiftY, _options.ShiftWidth, _options.ShiftHeight);

        private Rect CursorExclude => new(
            _options.CursorX - _options.CursorExcludeWidth / 2,
            _options.CursorY - _options.CursorExcludeHeight * 2 / 3,
            _options.CursorExcludeWidth,
            _options.CursorExcludeHeight);

        private Point2d Cursor => _cursorFound ?? new Point2d(_options.CursorX, _options.CursorY);

        /// <summary>画面でカーソルを探す（設定の位置の周り 120px）。見本が無い・見つからなければ null。</summary>
        private (Point2d Center, double Score)? FindCursor(Frame frame)
        {
            if (_cursorTemplate is null)
            {
                return null;
            }

            var around = new Rect(_options.CursorX - 120, _options.CursorY - 120, 240, 240);
            return _cursorTemplate.Find(frame.Bgr, around, _options.CursorMatchThreshold);
        }

        /// <summary>
        /// マップを開いた直後は、照準がプレイヤーの上に合っていてカーソルの見た目が違う（スティックを動かすといつものカーソルになる）。
        /// 画面でカーソルが見つからなければ、スティックを右・左に 1 回ずつ短く倒して（行って戻る）、いつものカーソルにする。
        /// </summary>
        private void WakeCursor(ref Frame current, CancellationToken cancellationToken)
        {
            if (_cursorTemplate is null || FindCursor(current) is not null)
            {
                return;
            }

            var around = new Rect(_options.CursorX - 200, _options.CursorY - 200, 400, 400);
            if (_cursorTemplate.FindOnPlayer(current.Bgr, around) is { } aim)
            {
                _log($"照準がプレイヤーの上にあります（見本との一致 {aim.Score:F2}）。スティックを右・左に少し倒していつものカーソルにします。");
            }
            else
            {
                _log("カーソルが見つからないので（マップを開いた直後はプレイヤーの上の照準になっています）、スティックを右・左に少し倒していつものカーソルにします。");
            }

            foreach (byte x in new byte[] { 255, 1 })
            {
                _io.SetLeftStick(x, 128);
                try
                {
                    _io.Wait(50, cancellationToken);
                }
                finally
                {
                    _io.Release();
                }

                _io.Wait(450, cancellationToken);
            }

            current.Dispose();
            current = Frame.Capture(_io, cancellationToken);
            if (FindCursor(current) is null)
            {
                _log("それでもカーソルが見つかりませんでした。");
            }
        }

        /// <summary>最初に 1 回、カーソルの本当の位置を調べる（設定から 3px 以上ずれていればそれを使う）。</summary>
        private void CalibrateCursor(Frame frame)
        {
            if (FindCursor(frame) is not { } found)
            {
                if (_cursorTemplate is not null)
                {
                    _log($"画面でカーソルが見つからなかったので、設定の位置 ({_options.CursorX}, {_options.CursorY}) を使います。");
                }

                return;
            }

            var configured = new Point2d(_options.CursorX, _options.CursorY);
            if (MapVision.Distance(found.Center, configured) >= 3 && MapVision.Distance(found.Center, configured) <= 60)
            {
                // 地図座標でのカーソルの位置は変えずに、画面での位置だけ直す。
                Point2d onMap = Cursor + _view;
                _cursorFound = new Point2d(Math.Round(found.Center.X), Math.Round(found.Center.Y));
                _view = onMap - Cursor;
                _log($"カーソルは画面の ({_cursorFound.Value.X:F0}, {_cursorFound.Value.Y:F0}) にあります（一致度 {found.Score:F2}、設定は {_options.CursorX}, {_options.CursorY}）。");
            }
        }

        /// <summary>
        /// カーソルの周り（CursorSnapRadius）にそらをとぶアイコンが見えれば、それにカーソルを合わせる。
        /// prefer を渡すと、その画面位置に一番近いアイコンを選ぶ（無ければカーソルに一番近いアイコン）。
        /// カーソルとアイコンを毎回画面で見て、スティックを少しずつ倒して合わせる。合えば true。
        /// </summary>
        private bool SnapToNearbyIcon(ref Frame current, Point2d? prefer, CancellationToken cancellationToken, double? searchRadius = null)
        {
            double radius = searchRadius ?? _options.CursorSnapRadius;
            for (int step = 0; step < 10; step++)
            {
                Point2d cursor = FindCursor(current)?.Center ?? Cursor;
                List<DetectedIcon> near = MapVision.DetectIcons(current.Bgr, _icons, ShiftArea, _options.IconMatchThreshold, _options.IconScales)
                    .Where(icon => MapVision.Distance(icon.Center, cursor) <= radius)
                    .ToList();
                if (near.Count == 0)
                {
                    return step > 0 && IconUnderCursor(current);
                }

                Point2d aim = prefer is Point2d wanted ? wanted : cursor;
                DetectedIcon icon = near.OrderBy(found => MapVision.Distance(found.Center, aim)).First();
                if (prefer is not null && MapVision.Distance(icon.Center, aim) > SnapRadius + 8)
                {
                    // 狙った場所のアイコンは見えない（カーソルに隠れているなど）。別のアイコンへは動かさない。
                    return false;
                }
                Point2d delta = icon.Center - cursor;
                double distance = Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
                // ゲームではアイコンがカーソルの輪の中に入れば選べる。輪の中心近くまで寄せる。
                if (distance <= Math.Min(_options.Tolerance, _options.CursorRingRadius * 0.5))
                {
                    if (step > 0)
                    {
                        _log($"カーソルの近くのそらをとぶアイコンに合わせました（ずれ {distance:F0}px）。");
                    }

                    return true;
                }

                // 合わせた後は、次の目標の画面位置もアイコンと一緒に動く。
                prefer = icon.Center;
                Point2d direction = delta * (1 / distance);
                // 近いので半分だけ倒して少しずつ動かす。
                byte x = (byte)Math.Clamp(Math.Round(128 + direction.X * 64), 0, 255);
                byte y = (byte)Math.Clamp(Math.Round(128 + direction.Y * 64), 0, 255);
                Point2d moved = StickPulse(ref current, x, y, direction, distance * 0.8, false, cancellationToken);
                prefer = prefer.Value - moved;
            }

            return false;
        }

        // ------------------------------------------------------------------
        // 地図を作る
        // ------------------------------------------------------------------

        private sealed class IconAccumulator
        {
            public double SumX;
            public double SumY;
            public int Count;
            public double BestScore;
            public string Kind = string.Empty;

            public double X => SumX / Count;
            public double Y => SumY / Count;
        }

        /// <summary>
        /// マップを左上の端まで動かし、そこから右へ端まで → 少し下 → 左へ端まで … と動かしながら、
        /// 見えたそらをとぶアイコンをすべて記録する。マップは開いて縮尺をそろえた状態で呼ぶ。
        /// </summary>
        public MapAtlas Scan(string zoomSequence, CancellationToken cancellationToken)
        {
            RequireIcons();
            Rect area = ShiftArea;
            int stepX = (int)(area.Width * Math.Clamp(_options.ScanStepRatio, 0.1, 0.33));
            int stepY = (int)(area.Height * Math.Clamp(_options.ScanStepRatio, 0.1, 0.33));
            var icons = new List<IconAccumulator>();
            using var mosaic = new MapMosaicBuilder(_options.AtlasScale);
            int pulses = 0;

            Frame current = Frame.Capture(_io, cancellationToken);
            Point2d cornerView = default;
            try
            {
                _view = new Point2d();
                _log("マップを左上の端まで動かします。");
                int still = 0;
                for (int i = 0; i < 80 && still < 2; i++)
                {
                    Point2d moved = Pulse(ref current, -1, -1, Math.Min(stepX, stepY), cancellationToken);
                    still = Math.Abs(moved.X) < Math.Min(stepX, stepY) * EdgeRatio && Math.Abs(moved.Y) < Math.Min(stepX, stepY) * EdgeRatio ? still + 1 : 0;
                }

                cornerView = _view;
                _log("左上に着きました。右・下へ順に動かしてアイコンを記録します。");
                Record(current, icons, mosaic);
                int direction = 1;
                int row = 1;
                bool limitReached = false;
                while (!limitReached)
                {
                    int stalls = 0;
                    while (stalls < 2)
                    {
                        if (++pulses > _options.ScanMaxPulses)
                        {
                            limitReached = true;
                            break;
                        }

                        Point2d moved = Pulse(ref current, direction, 0, stepX, cancellationToken);
                        Record(current, icons, mosaic);
                        stalls = Math.Abs(moved.X) < stepX * EdgeRatio ? stalls + 1 : 0;
                    }

                    _log($"{row} 行目を記録しました（ここまでのアイコン {icons.Count} 個）。");
                    if (limitReached)
                    {
                        _log($"スティックを倒す回数が上限（{_options.ScanMaxPulses} 回）に達したので、ここまでで地図を作ります。");
                        break;
                    }

                    Point2d down = Pulse(ref current, 0, 1, stepY, cancellationToken);
                    if (Math.Abs(down.Y) < stepY * EdgeRatio)
                    {
                        // カーソルが端から戻る間はマップが動かないことがあるので、もう一度だけ試す。
                        down = Pulse(ref current, 0, 1, stepY, cancellationToken);
                        if (Math.Abs(down.Y) < stepY * EdgeRatio)
                        {
                            break;
                        }
                    }

                    pulses += 1;
                    StartNewRow();
                    Record(current, icons, mosaic);
                    direction = -direction;
                    row++;
                }
            }
            finally
            {
                current.Dispose();
                ClearRows();
            }

            (Mat overview, Point2d origin, int width, int height) = mosaic.Build();
            using (overview)
            {
                var atlas = new MapAtlas
                {
                    CreatedAt = DateTime.Now,
                    ZoomSequence = zoomSequence,
                    Width = width,
                    Height = height,
                    Scale = Math.Max(1, _options.AtlasScale),
                    OverviewPng = overview.ImEncode(".png"),
                    CornerViewX = Math.Round(cornerView.X - origin.X, 1),
                    CornerViewY = Math.Round(cornerView.Y - origin.Y, 1)
                };

                int id = 1;
                foreach (IconAccumulator icon in icons.OrderBy(icon => icon.Y).ThenBy(icon => icon.X))
                {
                    double x = icon.X - origin.X;
                    double y = icon.Y - origin.Y;
                    atlas.Icons.Add(new MapIcon
                    {
                        Id = id++,
                        X = Math.Round(x, 1),
                        Y = Math.Round(y, 1),
                        Block = atlas.BlockOf(x, y),
                        Kind = icon.Kind,
                        Score = Math.Round(icon.BestScore, 3),
                        Seen = icon.Count
                    });
                }

                _log($"地図を作りました: {atlas}。ブロックごとの数 {atlas.DescribeBlocks()}");
                return atlas;
            }
        }

        // 走査中の、前の行と今の行の画面（半分の大きさ）。行の切り替わりで下へ動かした量の測り違いを、
        // 前の行の画面と重ねて直すのに使う。
        private List<(Point2d View, Mat Half)> _previousRow = new();
        private List<(Point2d View, Mat Half)> _currentRow = new();

        private void StartNewRow()
        {
            foreach ((_, Mat half) in _previousRow)
            {
                half.Dispose();
            }

            _previousRow = _currentRow;
            _currentRow = new List<(Point2d View, Mat Half)>();
        }

        private void ClearRows()
        {
            StartNewRow();
            StartNewRow();
        }

        /// <summary>
        /// 前の行の、横の位置が一番近い画面と今の画面を重ねて、View のずれを直す。
        /// 模様のはっきりした所で重なったときだけ直す（海など模様の少ない所では直さない）。
        /// </summary>
        private void CorrectWithPreviousRow(Frame frame)
        {
            using var half = new Mat();
            Cv2.Resize(frame.Gray, half, new Size(), 0.5, 0.5, InterpolationFlags.Area);
            var reference = _previousRow
                .Where(item => Math.Abs(item.View.X - _view.X) < _options.ShiftWidth * 0.25)
                .OrderBy(item => Math.Abs(item.View.X - _view.X))
                .FirstOrDefault();
            if (reference.Half is not null)
            {
                Rect area = ShiftArea;
                var smallArea = new Rect(area.X / 2, area.Y / 2, area.Width / 2, area.Height / 2);
                Rect exclude = CursorExclude;
                var smallExclude = new Rect(exclude.X / 2, exclude.Y / 2, exclude.Width / 2, exclude.Height / 2);
                using var region = new Mat(half, smallArea);
                Cv2.MeanStdDev(region, out _, out Scalar deviation);
                // 前の行の画面から見た、今の画面のマップの絵の動き（半分の大きさ）。
                var predicted = new Point2d((reference.View.X - _view.X) / 2, (reference.View.Y - _view.Y) / 2);
                if (deviation.Val0 >= 12 &&
                    MapVision.MatchAround(reference.Half, half, smallArea, smallExclude, predicted, 50) is { } found &&
                    found.Score >= 0.8)
                {
                    double predictedScore = MapVision.OverlapScore(reference.Half, half, smallArea, smallExclude, predicted);
                    var correction = new Point2d((found.Shift.X - predicted.X) * 2, (found.Shift.Y - predicted.Y) * 2);
                    if (Math.Abs(correction.X) + Math.Abs(correction.Y) >= 3 && found.Score - predictedScore >= 0.03)
                    {
                        _view -= correction;
                    }
                }
            }

            _currentRow.Add((_view, half.Clone()));
        }

        private void Record(Frame frame, List<IconAccumulator> icons, MapMosaicBuilder mosaic)
        {
            CorrectWithPreviousRow(frame);
            List<DetectedIcon> detected = Detect(frame);

            // 前に記録したアイコンが少しずれて見えたら、ずれの分だけ View を直す（動いた量の測り違いが積み重ならないように）。
            var offsets = new List<Point2d>();
            foreach (DetectedIcon icon in detected)
            {
                var position = new Point2d(icon.Center.X + _view.X, icon.Center.Y + _view.Y);
                List<IconAccumulator> near = icons
                    .Where(known => known.Kind == icon.Kind && Math.Abs(known.X - position.X) <= AnchorDistance && Math.Abs(known.Y - position.Y) <= AnchorDistance)
                    .ToList();
                if (near.Count == 1)
                {
                    offsets.Add(new Point2d(position.X - near[0].X, position.Y - near[0].Y));
                }
            }

            if (offsets.Count > 0)
            {
                var correction = new Point2d(Median(offsets.Select(offset => offset.X)), Median(offsets.Select(offset => offset.Y)));
                if (Math.Abs(correction.X) > 1.5 || Math.Abs(correction.Y) > 1.5)
                {
                    _view -= correction;
                }
            }

            mosaic.Add(frame.Gray, ShiftArea, CursorExclude, _view);
            double mergeDistance = SnapRadius * 0.6;
            foreach (DetectedIcon icon in detected)
            {
                double x = icon.Center.X + _view.X;
                double y = icon.Center.Y + _view.Y;
                IconAccumulator? same = icons
                    .Where(known => Math.Abs(known.X - x) <= mergeDistance && Math.Abs(known.Y - y) <= mergeDistance)
                    .MinBy(known => Math.Abs(known.X - x) + Math.Abs(known.Y - y));
                if (same is null)
                {
                    icons.Add(new IconAccumulator { SumX = x, SumY = y, Count = 1, BestScore = icon.Score, Kind = icon.Kind });
                    continue;
                }

                same.SumX += x;
                same.SumY += y;
                same.Count++;
                if (icon.Score > same.BestScore)
                {
                    same.BestScore = icon.Score;
                    same.Kind = icon.Kind;
                }
            }
        }

        private static double Median(IEnumerable<double> values)
        {
            double[] sorted = values.Order().ToArray();
            return sorted.Length == 0 ? 0 : sorted.Length % 2 == 1
                ? sorted[sorted.Length / 2]
                : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
        }

        // ------------------------------------------------------------------
        // 目的地へカーソルを合わせる
        // ------------------------------------------------------------------

        /// <summary>
        /// 目的地へカーソルを合わせる。マップは開いて縮尺をそろえた状態で呼ぶ。
        /// 地図があって目的地の地図座標が分かっていれば、目的地に近いアイコンから順に、
        /// 無ければ今の画面に見えるアイコンをカーソルに近い順に、カーソルを合わせて目的地の画像と照合する。
        /// 戻り値は一致したときの一致度。どれとも一致しなければ NavigationException。
        /// </summary>
        public double AlignToDestination(MapDestination destination, Mat destinationTemplate, MapAtlas? atlas, CancellationToken cancellationToken)
        {
            RequireIcons();
            Frame current = Frame.Capture(_io, cancellationToken);
            try
            {
                List<(Point2d Position, string Label)> candidates = BuildCandidates(destination, atlas, current);
                for (int index = 0; index < candidates.Count; index++)
                {
                    (Point2d target, string label) = candidates[index];
                    _log($"候補 {index + 1}/{candidates.Count}: {label} にカーソルを合わせます。");
                    if (!MoveCursorTo(target, ref current, cancellationToken))
                    {
                        continue;
                    }

                    double score = VerifyDestination(destinationTemplate, ref current, cancellationToken);
                    if (score >= _options.MatchThreshold)
                    {
                        _log($"「{destination.Name}」と一致しました（一致度 {score:F2}）。");
                        return score;
                    }

                    _log($"「{destination.Name}」ではありませんでした（一致度 {score:F2} < {_options.MatchThreshold:F2}）。次の候補へ進みます。");
                }

                throw new NavigationException(
                    $"候補のアイコン {candidates.Count} 個にカーソルを合わせましたが、「{destination.Name}」と一致しませんでした。" +
                    "縮尺そろえが登録したときと同じか確かめるか、目的地を登録し直してください。");
            }
            finally
            {
                current.Dispose();
                _overview?.Dispose();
                _overview = null;
            }
        }

        // ------------------------------------------------------------------
        // 左上を原点にした地図（MapAtlas）と札の名前
        // ------------------------------------------------------------------

        /// <summary>マップを左上の端まで動かして、View を地図の原点合わせの値にする。</summary>
        private void GoToOrigin(MapAtlas atlas, ref Frame current, CancellationToken cancellationToken)
        {
            Rect area = ShiftArea;
            double step = Math.Min(area.Width, area.Height) * 0.3;
            _log("マップを左上の端まで動かして、原点を合わせます。");
            List<MapStep>? recording = _recording;
            _recording = null;
            int still = 0;
            for (int i = 0; i < 80 && still < 2; i++)
            {
                Point2d moved = Pulse(ref current, -1, -1, step, cancellationToken);
                still = Math.Abs(moved.X) < step * EdgeRatio && Math.Abs(moved.Y) < step * EdgeRatio ? still + 1 : 0;
            }

            _view = new Point2d(atlas.CornerViewX ?? 0, atlas.CornerViewY ?? 0);
            _recording = recording;
        }

        /// <summary>覚えた操作を順に流す。1 回ごとに画面が止まるのを待ち、動いた量で位置（View）を進める。</summary>
        private void ReplaySteps(IReadOnlyList<MapStep> steps, ref Frame current, CancellationToken cancellationToken)
        {
            foreach (MapStep step in steps)
            {
                RawStep(step.X, step.Y, step.Milliseconds, ref current, cancellationToken);
            }
        }

        // 離すのがこれより遅れたら、頼んだ時間ではなく実際に倒していた時間で数える。
        private const int HoldToleranceMilliseconds = 30;

        // 直前の RawStep で実際に倒していた時間と、それが頼んだ時間より長かったか。
        private int _lastStepMilliseconds;
        private bool _lastStepHeldLong;

        /// <summary>スティックを (x, y) に milliseconds だけ倒して離し、画面が止まってから動いた量を測って View を進める。</summary>
        private Point2d RawStep(byte x, byte y, int milliseconds, ref Frame current, CancellationToken cancellationToken)
        {
            var direction = new Point2d((x - 128) / 127.0, (y - 128) / 127.0);
            double length = Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
            bool full = length > 0.75;
            double msPerPixel = full ? _fullMsPerPixel : _halfMsPerPixel;
            // 画面側の処理が詰まるなどして、離すのが遅れることがある（50ms のつもりが 688ms など）。
            // 遅れたときは、実際に倒していた時間で動いた量を見積もる。
            long pressed = _io.NowMilliseconds;
            long held = milliseconds;
            _io.SetLeftStick(x, y);
            try
            {
                _io.Wait(milliseconds, cancellationToken);
                held = _io.NowMilliseconds - pressed;
            }
            finally
            {
                _io.Release();
            }

            _lastStepHeldLong = held > milliseconds + HoldToleranceMilliseconds;
            if (_lastStepHeldLong)
            {
                _log($"スティックを離すのが遅れました（{milliseconds}ms のつもりが約 {held}ms）。実際の時間で数えます。");
                milliseconds = (int)Math.Min(held, int.MaxValue);
            }

            _lastStepMilliseconds = milliseconds;
            _recording?.Add(new MapStep { X = x, Y = y, Milliseconds = milliseconds });
            Frame next = CaptureWhenStill(current, true, cancellationToken);
            Point2d unit = length > 0 ? direction * (1 / length) : new Point2d();
            Point2d moved = MeasureViewChange(current, next, unit * (milliseconds / msPerPixel), full ? _fullCalibrated : _halfCalibrated);
            current.Dispose();
            current = next;
            _view += moved;
            return moved;
        }

        // ------------------------------------------------------------------
        // 手動の地図作成（Debug メニュー）。1 回ずつ操作して、画面が止まってから位置を測る。
        // ------------------------------------------------------------------

        /// <summary>今のカーソルの地図座標（原点合わせの後なら左上からの座標）。</summary>
        public Point2d ManualPosition => Cursor + _view;

        /// <summary>原点合わせの後の操作（登録すると、その地点の道順になる）。</summary>
        public List<MapStep> ManualSteps { get; } = new();

        /// <summary>原点合わせをしたか（していなければ座標は仮）。</summary>
        public bool ManualOriginKnown { get; private set; }

        /// <summary>手動の操作を始める（今の画面を取る）。地図があれば縮小画像で今の位置を探す。</summary>
        public void ManualStart(MapAtlas? atlas, CancellationToken cancellationToken)
        {
            _manualFrame?.Dispose();
            _manualFrame = Frame.Capture(_io, cancellationToken);
            ManualSteps.Clear();
            ManualOriginKnown = false;
            CalibrateCursor(_manualFrame);
            if (atlas is not null && atlas.OverviewPng.Length > 0)
            {
                using Mat overview = DecodeOverview(atlas);
                (Point2d view, double score) = MapVision.Localize(overview, _manualFrame.Gray, ShiftArea, CursorExclude, atlas.Scale);
                if (score >= _options.LocalizeThreshold + 0.1)
                {
                    _view = view;
                    _log($"今のカーソルは地図の ({ManualPosition.X:F0}, {ManualPosition.Y:F0}) です（地図の画像との一致度 {score:F2}。道順を覚えるには原点合わせから始めてください）。");
                }
            }
        }

        /// <summary>左上の端まで動かして原点を合わせる。地図が無ければ、ここを新しい地図の原点 (0, 0) の基準にする。</summary>
        public Point2d ManualOrigin(MapAtlas? atlas, CancellationToken cancellationToken)
        {
            Frame current = _manualFrame ?? Frame.Capture(_io, cancellationToken);
            GoToOrigin(atlas ?? new MapAtlas { CornerViewX = -Cursor.X, CornerViewY = -Cursor.Y }, ref current, cancellationToken);
            _manualFrame = current;
            ManualSteps.Clear();
            ManualGrid = new Point2d();
            ManualOriginKnown = true;
            _log($"原点を合わせました。カーソルは地図の ({ManualPosition.X:F0}, {ManualPosition.Y:F0}) です。");
            return ManualPosition;
        }

        /// <summary>カーソルが吸い付く（ロックされる）アイコンの見本（MapIcons のプレイヤー・カーソル以外全部）。無ければそらをとぶの見本を使う。</summary>
        public List<MapIconTemplate>? LockIcons { get; set; }

        /// <summary>手動の移動で、前の操作の後にスティックを倒すまで空ける時間（ms）。早すぎるとゲームが受け付けないことがある。</summary>
        public int ManualGapMilliseconds { get; set; } = 200;

        /// <summary>カーソルの輪の中に、吸い付くアイコン（テラスタル・アジト・そらをとぶなど）があるか。</summary>
        private bool LockIconUnderCursor(Frame frame) => IconLikeUnderCursor(frame) || LockTemplateUnderCursor(frame);

        /// <summary>
        /// カーソルの輪の中（真ん中から 12px）に、アイコンらしいもの（白い縁と色の濃い部分）があるか。
        /// テラスタルの 6 角形はカーソルが重なると見本と合いにくいので、形ではなく色で見る。海・陸・道はほぼ白が無いので当たらない。
        /// </summary>
        private bool IconLikeUnderCursor(Frame frame)
        {
            const int radius = 12;
            var center = new Point((int)Math.Round(Cursor.X), (int)Math.Round(Cursor.Y));
            var box = new Rect(center.X - radius, center.Y - radius, radius * 2 + 1, radius * 2 + 1)
                .Intersect(new Rect(0, 0, frame.Bgr.Width, frame.Bgr.Height));
            if (box.Width <= 0 || box.Height <= 0)
            {
                return false;
            }

            using var region = new Mat(frame.Bgr, box);
            using var hsv = new Mat();
            Cv2.CvtColor(region, hsv, ColorConversionCodes.BGR2HSV);
            int total = 0, white = 0, saturated = 0, olive = 0;
            for (int y = 0; y < box.Height; y++)
            {
                for (int x = 0; x < box.Width; x++)
                {
                    int ox = box.X + x - center.X, oy = box.Y + y - center.Y;
                    if (ox * ox + oy * oy > radius * radius)
                    {
                        continue;
                    }

                    Vec3b pixel = hsv.At<Vec3b>(y, x);
                    total++;
                    if (pixel.Item1 < 40 && pixel.Item2 > 200)
                    {
                        white++;
                    }
                    else if (pixel.Item1 > 120)
                    {
                        saturated++;
                    }

                    // アジト（hideout）の黄土色の四角。縁は白ではなくクリーム色なので、白では見つからない。
                    if (pixel.Item0 is >= 18 and <= 34 && pixel.Item1 >= 110 && pixel.Item2 is >= 90 and <= 190)
                    {
                        olive++;
                    }
                }
            }

            // 色の濃いテラスタル（炎・水など）は白い縁が細く、灰色・黒のテラスタル（悪・鋼・岩・ノーマルなど）は白い部分が多い。
            // アジトは黄土色が多い（地図の砂漠・道はもっと明るいので当たらない）。
            return total > 0 && (white >= total * 0.10 || (white >= total * 0.04 && saturated >= total * 0.12) || olive >= total * 0.30);
        }

        private bool LockTemplateUnderCursor(Frame frame) =>
            // アイコンの種類が多いので、カーソルの周りだけを探す。
            MapVision.DetectIcons(frame.Bgr, LockIcons ?? _icons,
                    new Rect((int)Cursor.X - 70, (int)Cursor.Y - 70, 140, 140).Intersect(new Rect(0, 0, NavigationImages.BaseWidth, NavigationImages.BaseHeight)),
                    _options.IconMatchThreshold, _options.IconScales)
                .Any(icon => MapVision.Distance(icon.Center, Cursor) <= _options.CursorRingRadius * 1.25);

        /// <summary>手動の地図作成での座標（座標リセットした所 = 0, 0。通常の 1 回の移動 = 1 マス）。</summary>
        public Point2d ManualGrid { get; private set; }

        // 札の名前を直すのに使う地図（地図に登録した名前）。
        private MapAtlas? _namesAtlas;

        // 最後に ReadPopup で読んだ札が、知っている名前だったか。
        private bool _lastPopupKnown;

        /// <summary>札の読み直しに使う名前: 地図に登録した名前（先）と地点一覧の名前。</summary>
        private List<string> KnownNames()
        {
            var names = new List<string>();
            if (_namesAtlas is not null)
            {
                names.AddRange(_namesAtlas.Icons.Select(icon => icon.Name).OfType<string>().Where(name => name.Length > 0));
            }

            names.AddRange(MapNames.DefaultListNames);
            return names;
        }

        /// <summary>AlignFromHere で、登録した座標から離れた所で目的地の札が出たとき、その所の座標（見込み）。座標を直す候補。</summary>
        public Point2d? LastAlignSuggestion { get; private set; }

        // 札を使わずに、前の地点から数えた座標のまま向かうときの印。
        private const string FallbackHere = "\u0001前の座標";

        /// <summary>AlignFromHere で合わなかったときの原因（合ったら null）。</summary>
        public string? LastAlignFailure { get; private set; }

        /// <summary>AlignFromHere で最後に読んだ札の名前（読めなければ null）。</summary>
        public string? LastAlignName { get; private set; }

        /// <summary>手動の操作の履歴（取り消し用）: 足した道順の数、座標の変化、地図の画素の変化。</summary>
        private readonly Stack<(int Steps, Point2d Grid, Point2d View)> _manualHistory = new();

        /// <summary>
        /// 直前の操作の記録（座標と道順）を取り消す。カーソルが実際には動かなかったとき（アイコンに吸い付いたなど）用。
        /// カーソルは動かさない。取り消せたら true。
        /// </summary>
        public bool ManualUndo()
        {
            if (!_manualHistory.TryPop(out var last))
            {
                _log("取り消せる操作がありません。");
                return false;
            }

            int remove = Math.Min(last.Steps, ManualSteps.Count);
            ManualSteps.RemoveRange(ManualSteps.Count - remove, remove);
            ManualGrid = RoundGrid(ManualGrid - last.Grid);
            _view -= last.View;
            _log($"直前の操作の記録を取り消しました。座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#})。");
            return true;
        }

        /// <summary>
        /// 今の場所を座標 (0, 0) にする（左上の端に合わせてから押す）。ここからの操作が、登録する地点の道順になる。
        /// 地図の画素の座標もここを (0, 0) にそろえる。
        /// </summary>
        public void ManualReset(MapAtlas atlas, CancellationToken cancellationToken)
        {
            _manualFrame ??= Frame.Capture(_io, cancellationToken);
            CalibrateCursor(_manualFrame);
            _view = new Point2d(-Cursor.X, -Cursor.Y);
            atlas.CornerViewX = _view.X;
            atlas.CornerViewY = _view.Y;
            ManualSteps.Clear();
            _manualHistory.Clear();
            ManualGrid = new Point2d();
            ManualOriginKnown = true;
            _log("座標をリセットしました。ここが (0, 0) です。");
        }

        /// <summary>
        /// (dx, dy)（-1, 0, 1）の向きにスティックを全部倒して milliseconds だけ動かし、画面が止まってから動いた量を測る。
        /// 座標は、通常の時間（unitMilliseconds）の上下左右 1 回をちょうど 1 マスとして数える。
        /// 斜め・長めの移動は、測った量を 1 マスの量（覚えたもの）で割って小数で数える（測れなければ時間の比で見積もる）。
        /// </summary>
        public Point2d ManualStep(MapAtlas? atlas, int dx, int dy, int milliseconds, int unitMilliseconds, CancellationToken cancellationToken)
        {
            ManualMove(atlas, dx, dy, milliseconds, unitMilliseconds, cancellationToken);
            return ManualGrid;
        }

        /// <summary>
        /// 1 回動かす本体。動いたら true。
        /// 画面（カーソルの周りを除く）が前と変わっていなければ「動かなかった」（ロック・端）として、座標も道順も変えない。
        /// 画面は変わったのに動いた量を測れないとき（海の上など模様が少ない所）は、倒した時間の分だけ動いたものとして数える。
        /// </summary>
        private bool ManualMove(MapAtlas? atlas, int dx, int dy, int milliseconds, int unitMilliseconds, CancellationToken cancellationToken) =>
            ManualMove(atlas, dx, dy, milliseconds, unitMilliseconds, null, cancellationToken);

        private bool ManualMove(MapAtlas? atlas, int dx, int dy, int milliseconds, int unitMilliseconds, bool? lockedBefore, CancellationToken cancellationToken)
        {
            _lastMoveUnmeasured = false;
            // 前の操作の直後に倒すと受け付けられないことがあるので、少し空ける。
            _io.Wait(Math.Max(0, ManualGapMilliseconds), cancellationToken);
            _manualFrame?.Dispose();
            _manualFrame = Frame.Capture(_io, cancellationToken);
            Frame current = _manualFrame;
            bool locked = lockedBefore ?? LockIconUnderCursor(current);
            milliseconds = Math.Max(1, milliseconds);
            double length = Math.Sqrt(dx * dx + dy * dy);
            byte x = (byte)Math.Clamp(Math.Round(128 + dx / length * 127), 0, 255);
            byte y = (byte)Math.Clamp(Math.Round(128 + dy / length * 127), 0, 255);
            Point2d before = ManualPosition;
            Point2d? cursorBefore = FindCursor(current)?.Center;
            using Mat beforeGray = current.Gray.Clone();
            Point2d moved = RawStep(x, y, milliseconds, ref current, cancellationToken);
            Point2d? cursorAfter = FindCursor(current)?.Center;
            _manualFrame = current;
            // 離すのが遅れたときは、実際に倒していた時間の分だけ動いている。
            bool heldLong = _lastStepHeldLong;
            milliseconds = _lastStepMilliseconds;
            double change = MeanDifference(beforeGray, current.Gray, ShiftArea, CursorExclude);

            // 地図の端では地図が止まってカーソルが画面の上を動くので、その分も足す。
            Point2d delta = ManualPosition - before;
            if (cursorBefore is Point2d cb && cursorAfter is Point2d ca)
            {
                delta += ca - cb;
            }

            string pixels = $"動いた量 ({delta.X:+0;-0;0}, {delta.Y:+0;-0;0})px";
            bool cursorMoved = cursorBefore is Point2d c0 && cursorAfter is Point2d c1 && MapVision.Distance(c0, c1) >= 3;
            // カーソルが動かなくなるのは、吸い付くアイコンに当たっているときだけ。
            // そのときに画面が変わらなければ「位置が変わっていない」として、座標は変えず、道順にも入れない。
            // アイコンが無ければ（海の上など、画面がほとんど変わらない所も）動いたものとして数える。
            bool screenSame = change < _options.StillThreshold * 0.5 && !cursorMoved && Math.Abs(delta.X) < 3 && Math.Abs(delta.Y) < 3;
            bool lockedAfter = LockIconUnderCursor(current);
            if (screenSame && (locked || lockedAfter))
            {
                _view = before - Cursor;
                _log($"{pixels}: アイコンにロックされて動きませんでした。座標はそのまま ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#}) です。" +
                     (milliseconds <= unitMilliseconds ? "抜け出すには「長め」で動かしてください。" : ""));
                return false;
            }

            ManualSteps.Add(new MapStep { X = x, Y = y, Milliseconds = milliseconds });
            bool straight = dx == 0 || dy == 0;
            var nominal = new Point2d(dx, dy) * (milliseconds / (double)unitMilliseconds * (straight ? 1 : 1 / Math.Sqrt(2)));
            Point2d grid;
            Point2d viewChange = ManualPosition - before;
            if (Math.Abs(delta.X) < 3 && Math.Abs(delta.Y) < 3)
            {
                // 画面は変わったが、模様が少なくて動いた量を測れなかった（海の上など）。倒した時間の分だけ動いたものとして数える。
                grid = nominal;
                Point2d estimate = atlas?.GridPixelsX is double gx && atlas.GridPixelsY is double gy
                    ? new Point2d(grid.X * gx, grid.Y * gy)
                    : new Point2d();
                _view += estimate;
                viewChange += estimate;
                ManualGrid = RoundGrid(ManualGrid + grid);
                _manualHistory.Push((1, grid, viewChange));
                _log($"動いた量を測れませんでした（海の上など）。倒した時間の分だけ数えます → 座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#})。");
                _lastMoveUnmeasured = true;
                return true;
            }

            // 普通の 1 回でも、1 マスちょうどとは限らない（ときどき 1.3 マスほど動き、離すのが遅れるともっと動く）。
            // 測った量が 1 マスと違えば、1 マスと決めつけずに測った量で数える。
            double fromOneCell = ToGrid(atlas, delta) is Point2d counted ? Distance(counted, new Point2d(dx, dy)) : 0;
            if (straight && !heldLong && milliseconds == unitMilliseconds && !locked && !lockedAfter && fromOneCell < 0.6)
            {
                grid = fromOneCell < 0.2 ? new Point2d(dx, dy) : ToGrid(atlas, delta) ?? nominal;
                if (atlas is not null)
                {
                    atlas.GridStepMilliseconds = unitMilliseconds;
                    LearnGridPixels(atlas, dx != 0 ? Math.Abs(delta.X) : null, dy != 0 ? Math.Abs(delta.Y) : null);
                }
            }
            else
            {
                // アイコンに吸い寄せられた・抜け出した・斜め・長め: 1 マスちょうどではないので、地図が実際に動いた量から小数で数える。
                grid = ToGrid(atlas, delta) ?? nominal;
                if (lockedAfter && !locked)
                {
                    _log("アイコンに吸い寄せられたので、実際に動いた量で座標を数えます。");
                }
            }

            ManualGrid = RoundGrid(ManualGrid + grid);
            _manualHistory.Push((1, grid, viewChange));
            _log($"{pixels} → 座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#})。");
            return true;
        }

        /// <summary>
        /// 1 マス動かす。カーソルが吸い付くアイコンに当たっていれば、はじめから長め（longMilliseconds）で抜け出す。
        /// それでも動かなければ、倍・4 倍の時間で試す。どれでも動かなければ false。
        /// </summary>
        private bool ManualMoveEscaping(MapAtlas atlas, int dx, int dy, int unitMilliseconds, int longMilliseconds, CancellationToken cancellationToken, Point2d? target = null, string? destinationName = null)
        {
            _manualFrame ??= Frame.Capture(_io, cancellationToken);
            bool locked = LockIconUnderCursor(_manualFrame);
            if (!locked)
            {
                return ManualMove(atlas, dx, dy, unitMilliseconds, unitMilliseconds, false, cancellationToken);
            }

            if (target is not Point2d goal)
            {
                _log("カーソルがアイコンに当たっているので、長めに倒して抜け出します。");
                foreach (int milliseconds in new[] { longMilliseconds, longMilliseconds * 2, longMilliseconds * 4 })
                {
                    if (ManualMove(atlas, dx, dy, milliseconds, unitMilliseconds, true, cancellationToken))
                    {
                        return true;
                    }
                }

                return false;
            }

            // 目的地に近づく向きで抜ける（逆に抜けると戻ってきて同じアイコンに吸い付き、ループする）。
            // 前に同じ所でロックされたことがあれば、前と違う向き・長い時間から試す。
            List<(int X, int Y)> directions = EscapeDirections(goal, dx, dy);
            var spot = ((int)Math.Round(ManualGrid.X), (int)Math.Round(ManualGrid.Y));
            int round = _escapeRounds.TryGetValue(spot, out int previous) ? previous + 1 : 0;
            _escapeRounds[spot] = round;
            int shift = round % directions.Count;
            directions = directions.Skip(shift).Concat(directions.Take(shift)).ToList();
            // 目的地を大きく通り越して海などへ突き抜けないよう、目的地までの距離（＋1.5 マス）より長くは倒さない。
            int limit = Math.Max(longMilliseconds, (int)(unitMilliseconds * (Distance(goal, ManualGrid) + 1.5)));
            int[] durations = (round == 0 ? new[] { longMilliseconds, longMilliseconds * 2 } : new[] { longMilliseconds * 2, longMilliseconds * 4 })
                .Select(ms => Math.Min(ms, limit)).Distinct().ToArray();
            _log($"カーソルがアイコンに当たっているので、長めに倒して抜け出します（向き {string.Join(" → ", directions.Select(DirectionName))}" +
                 (round > 0 ? $"、ここでのロックは {round + 1} 回目なので長めから" : "") + "）。");
            foreach (int milliseconds in durations)
            {
                foreach ((int x, int y) in directions)
                {
                    double before = Distance(goal, ManualGrid);
                    if (!ManualMove(atlas, x, y, milliseconds, unitMilliseconds, true, cancellationToken))
                    {
                        continue;
                    }

                    // 動いたが、目的地に近づかずにまたアイコンに吸い付いた: 抜けられていない。
                    double after = Distance(goal, ManualGrid);
                    if (before - after < 0.5 && _manualFrame is not null && LockIconUnderCursor(_manualFrame))
                    {
                        // 吸い付いた所が目的地のことがある（数えた座標がずれていて、近づいたように見えない）。離れる前に札を読む。
                        if (destinationName is not null && ArrivedAt(destinationName, cancellationToken))
                        {
                            return true;
                        }

                        _log($"{DirectionName((x, y))}に動いたが、目的地に近づかずにまたアイコンに吸い付きました。");
                        continue;
                    }

                    return true;
                }
            }

            return false;
        }

        /// <summary>カーソルの所に目的地の札が出ていれば、着いたことにする（ArrivedByLabel に入れて true）。</summary>
        private bool ArrivedAt(string destinationName, CancellationToken cancellationToken)
        {
            if (_labels is null || _manualFrame is null)
            {
                return false;
            }

            // 吸い付いてすぐは札がまだ出ていないので、出るまで（1.5 秒ほど）待って読む。
            Frame frame = _manualFrame;
            string? label = ReadPopup(ref frame, cancellationToken, tries: 5);
            _manualFrame = frame;
            if (label is null || !_lastPopupKnown || !MapReference.NamesMatch(label, destinationName))
            {
                return false;
            }

            _log($"吸い付いた所の札が「{label}」なので、目的地に着きました（座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#})）。");
            ArrivedByLabel = label;
            return true;
        }

        // ロックされた所（マス）ごとの、抜け出しを試した回数（同じ所では向き・長さを変える）。
        private readonly Dictionary<(int, int), int> _escapeRounds = new();

        /// <summary>
        /// ロックから抜ける向きの候補（試す順）。目的地まで縦横どちらにも離れていれば斜め（両方に近づく）を先に、
        /// 次に離れている方の軸、その次にもう一方の軸。目的地を通り過ぎる向き・離れる向きは使わない。
        /// </summary>
        private List<(int X, int Y)> EscapeDirections(Point2d target, int dx, int dy)
        {
            Point2d gap = target - ManualGrid;
            int sx = Math.Abs(gap.X) > 0.5 ? Math.Sign(gap.X) : 0;
            int sy = Math.Abs(gap.Y) > 0.5 ? Math.Sign(gap.Y) : 0;
            var list = new List<(int X, int Y)>();
            void Add(int x, int y)
            {
                if ((x != 0 || y != 0) && !list.Contains((x, y)))
                {
                    list.Add((x, y));
                }
            }

            if (sx != 0 && sy != 0)
            {
                Add(sx, sy);
            }

            if (Math.Abs(gap.X) >= Math.Abs(gap.Y))
            {
                Add(sx, 0);
                Add(0, sy);
            }
            else
            {
                Add(0, sy);
                Add(sx, 0);
            }

            if (list.Count == 0)
            {
                Add(dx, dy);
            }

            return list;
        }

        private static string DirectionName((int X, int Y) direction) => direction switch
        {
            (1, 0) => "右",
            (-1, 0) => "左",
            (0, 1) => "下",
            (0, -1) => "上",
            (1, 1) => "右下",
            (1, -1) => "右上",
            (-1, 1) => "左下",
            (-1, -1) => "左上",
            _ => "?",
        };

        /// <summary>座標 target（マス）の近く（0.5 マス以内）まで、横→縦の順に 1 回ずつ動かす。着けば true。</summary>
        private bool ManualGoToGrid(MapAtlas atlas, Point2d target, int unitMilliseconds, int longMilliseconds, CancellationToken cancellationToken, string? destinationName = null)
        {
            ArrivedByLabel = null;
            var labelChecked = new HashSet<(int, int)>();
            var labelTries = new Dictionary<(int, int), int>();
            // 同じマスに何度も戻ってくる（アイコンに吸い寄せられて行ったり来たり）なら、縦を先に動かして別の道を通る。
            var visits = new Dictionary<(int, int), int>();
            bool verticalFirst = false;
            // 動いた量を測れない動き（海の上）が続いたときの、続く前の画面と回数。
            Mat? unmeasuredStart = null;
            int unmeasured = 0;
            try
            {
            for (int guard = 0; guard < 400; guard++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Point2d gap = target - ManualGrid;
                int sx = Math.Abs(gap.X) > 0.5 ? Math.Sign(gap.X) : 0;
                int sy = Math.Abs(gap.Y) > 0.5 ? Math.Sign(gap.Y) : 0;
                if (sx == 0 && sy == 0)
                {
                    return true;
                }

                var cell = ((int)Math.Round(ManualGrid.X), (int)Math.Round(ManualGrid.Y));
                int count = visits.TryGetValue(cell, out int seen) ? seen + 1 : 1;
                visits[cell] = count;
                if (count == 3)
                {
                    verticalFirst = !verticalFirst;
                    _log($"座標 ({cell.Item1}, {cell.Item2}) に何度も戻ってくるので、{(verticalFirst ? "縦" : "横")}を先に動かします。");
                }
                else if (count >= 6)
                {
                    _log($"座標 ({cell.Item1}, {cell.Item2}) の周りで行ったり来たりしているので止めます。");
                    return false;
                }

                (int dx, int dy) = verticalFirst
                    ? (sy == 0 ? sx : 0, sy)
                    : (sx, sx == 0 ? sy : 0);
                // アイコンに吸い付いたら、抜ける前に札を読む。目的地の札ならそこで着いたことにする（座標が少しずれていても）。
                // 地図にある別の地点の札なら、その地点の座標で今の座標を直してから抜ける。
                if (destinationName is not null && _labels is not null && _manualFrame is not null && !labelChecked.Contains(cell) && LockIconUnderCursor(_manualFrame))
                {
                    // 吸い付いてすぐは札がまだ出ていないので、出るまで（1.5 秒ほど）待って読む。
                    Frame frame = _manualFrame;
                    string? label = ReadPopup(ref frame, cancellationToken, tries: 5);
                    _manualFrame = frame;
                    if (label is not null || (labelTries.TryGetValue(cell, out int tried) ? tried + 1 : 1) >= 2)
                    {
                        labelChecked.Add(cell);
                    }

                    labelTries[cell] = labelTries.TryGetValue(cell, out int count0) ? count0 + 1 : 1;
                    if (label is not null && _lastPopupKnown)
                    {
                        if (MapReference.NamesMatch(label, destinationName))
                        {
                            _log($"吸い付いた所の札が「{label}」なので、目的地に着きました（座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#})）。");
                            ArrivedByLabel = label;
                            return true;
                        }

                        if (atlas.FindNamed(label) is { GridX: double kx, GridY: double ky } known && Distance(new Point2d(kx, ky), ManualGrid) <= 3)
                        {
                            _log($"吸い付いた所の札は「{label}」なので、今の座標を ({kx:0.#}, {ky:0.#}) に直して抜けます。");
                            _gridCorrection += new Point2d(kx, ky) - ManualGrid;
                            ManualGrid = new Point2d(kx, ky);
                        }
                    }
                }

                Mat? beforeMove = _manualFrame?.Gray.Clone();
                if (FastMoves && FastMove(atlas, gap, unitMilliseconds, cancellationToken))
                {
                    // 遠いので、まとめて長めに倒して動いた（細かい所は 1 マスずつ合わせる）。
                }
                else if (!ManualMoveEscaping(atlas, dx, dy, unitMilliseconds, longMilliseconds, cancellationToken, target, destinationName))
                {
                    beforeMove?.Dispose();
                    return false;
                }

                if (ArrivedByLabel is not null)
                {
                    beforeMove?.Dispose();
                    return true;
                }

                if (!_lastMoveUnmeasured)
                {
                    unmeasuredStart?.Dispose();
                    unmeasuredStart = null;
                    unmeasured = 0;
                    beforeMove?.Dispose();
                    continue;
                }

                if (unmeasuredStart is null)
                {
                    unmeasuredStart = beforeMove;
                }
                else
                {
                    beforeMove?.Dispose();
                }

                // 海の上で測れない動きが続いたら、本当に動いているかを、続く前の画面と比べて確かめる。
                // 全く変わっていなければ、カーソルが動けていない（端・海の向こう）ので、数えた分を取り消して止める。
                if (++unmeasured >= 4 && unmeasuredStart is not null && _manualFrame is not null)
                {
                    double change = MeanDifference(unmeasuredStart, _manualFrame.Gray, ShiftArea, CursorExclude);
                    if (change < _options.StillThreshold)
                    {
                        for (int i = 0; i < unmeasured; i++)
                        {
                            ManualUndo();
                        }

                        _log($"海の上で {unmeasured} 回倒しても画面が変わらないので、カーソルが動けていません。数えた分を取り消して止めます（座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#})）。");
                        LastMoveBlocked = true;
                        return false;
                    }

                    unmeasuredStart.Dispose();
                    unmeasuredStart = _manualFrame.Gray.Clone();
                    unmeasured = 0;
                }
            }

            return false;
            }
            finally
            {
                unmeasuredStart?.Dispose();
            }
        }

        /// <summary>
        /// 目的地まで遠い（4 マスより）ときは、1 マスずつではなく、まとめて長めに倒して近づく（残り 2 マスほど手前まで）。
        /// 1 回で動かすのは、動いた量を画面で測れる広さ（横 8・縦 4 マスほど）まで。オフなら 1 マスずつ。
        /// </summary>
        public bool FastMoves { get; set; } = true;

        private bool FastMove(MapAtlas atlas, Point2d gap, int unitMilliseconds, CancellationToken cancellationToken)
        {
            double ax = Math.Abs(gap.X), ay = Math.Abs(gap.Y);
            if (Math.Max(ax, ay) <= 4 || _manualFrame is null || LockIconUnderCursor(_manualFrame))
            {
                return false;
            }

            int fx = ax > 2 ? Math.Sign(gap.X) : 0;
            int fy = ay > 2 ? Math.Sign(gap.Y) : 0;
            // 斜めなら近い方の軸まで、まっすぐならその軸の残り。どちらも 2 マス手前で止める。
            double axis = fx != 0 && fy != 0 ? Math.Min(ax, ay) : fx != 0 ? ax : ay;
            double limit = fy != 0 ? 4 : 8;
            double cells = Math.Min(axis - 2, limit);
            if (cells < 2)
            {
                return false;
            }

            // 斜めは 1 回で縦横それぞれ 1/√2 マス進む（ManualMove の数え方と同じ）。
            double factor = fx != 0 && fy != 0 ? Math.Sqrt(2) : 1;
            int milliseconds = (int)Math.Round(unitMilliseconds * cells * factor);
            _log($"目的地まで遠いので、{DirectionName((fx, fy))}にまとめて {milliseconds}ms 倒します（約 {cells:0.#} マス）。");
            return ManualMove(atlas, fx, fy, milliseconds, unitMilliseconds, cancellationToken);
        }

        /// <summary>ManualGoToGrid の途中で吸い付いた所の札が目的地だったとき、その札（でなければ null）。</summary>
        private string? ArrivedByLabel { get; set; }

        // 札で今の座標を直した量の合計（動いた量と区別するため）。
        private Point2d _gridCorrection;

        // ReadKnownNameAround が返した札を読んだ後に動いた量（マス）。今の座標は、その札の地点の座標にこれを足した所。
        private Point2d _movedSinceName;

        // 最後の手動の動きが「動いた量を測れない（海の上）」だったか。
        private bool _lastMoveUnmeasured;

        /// <summary>ManualGoToGrid が、海の上でカーソルが動けなくなって止まったか。</summary>
        private bool LastMoveBlocked { get; set; }

        /// <summary>
        /// 座標リセットした左上 (0, 0) から 1 行ずつ回る: 右端まで進んだら 1 つ下がって左端まで、また 1 つ下がって右端まで…と
        /// 横 width・縦 height マスまで往復する。1 回動かすごとに、カーソルがそらをとぶ・ポケセンのマークに合わさっていれば
        /// 出ている札（名前）を読み、そのときの座標（マス）と (0, 0) からの道順を地図に登録する。
        /// 同じ名前が隣のマスでも出たら、マークがカーソルの真ん中に一番近かったマスにする。
        /// ロックされて動かないときは長め（longMilliseconds、さらに倍）で抜け出し、位置が変わらなければ座標は変えない。
        /// readEveryCell なら、マークが見えなくても毎マス札を読む（遅いが見落としが無い）。登録・更新した地点の数を返す。
        /// </summary>
        public int ManualSurvey(
            MapAtlas atlas,
            int width,
            int height,
            int rowSpacing,
            bool readEveryCell,
            int unitMilliseconds,
            int longMilliseconds,
            Action? onRegistered,
            CancellationToken cancellationToken)
        {
            _namesAtlas = atlas;
            if (!ManualOriginKnown)
            {
                throw new InvalidOperationException("先にマップの左上の端で「座標をリセット」を押してください。");
            }

            if (_labels is null)
            {
                throw new InvalidOperationException("文字認識が使えないので札を読めません。");
            }

            rowSpacing = Math.Max(1, rowSpacing);
            var best = new Dictionary<string, double>(StringComparer.Ordinal);
            int registered = 0;
            _log($"左上から 1 行ずつ回って、札の名前と座標を記録します（横 0〜{width}、縦 0〜{height}）。");
            if (!ManualGoToGrid(atlas, new Point2d(0, 0), unitMilliseconds, longMilliseconds, cancellationToken))
            {
                _log("(0, 0) に戻れませんでしたが、今の場所から続けます。");
            }

            registered += SurveyHere(atlas, best, readEveryCell, unitMilliseconds, onRegistered, cancellationToken);
            int row = 0;
            for (double rowY = 0; ; row++)
            {
                int direction = row % 2 == 0 ? 1 : -1;
                double rowEnd = direction > 0 ? width : 0;
                while (direction > 0 ? ManualGrid.X < rowEnd - 0.5 : ManualGrid.X > rowEnd + 0.5)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!ManualMoveEscaping(atlas, direction, 0, unitMilliseconds, longMilliseconds, cancellationToken))
                    {
                        _log($"座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#}) でアイコンのロックから抜け出せなかったので止めます。少し動かしてから続けてください。");
                        return registered;
                    }

                    registered += SurveyHere(atlas, best, readEveryCell, unitMilliseconds, onRegistered, cancellationToken);
                }

                rowY += rowSpacing;
                if (rowY > height + 0.01)
                {
                    break;
                }

                _log($"{row + 2} 行目（縦 {rowY:0}）へ下がります。");
                while (ManualGrid.Y < rowY - 0.5)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!ManualMoveEscaping(atlas, 0, 1, unitMilliseconds, longMilliseconds, cancellationToken))
                    {
                        _log($"座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#}) でアイコンのロックから抜け出せなかったので止めます。少し動かしてから続けてください。");
                        return registered;
                    }

                    registered += SurveyHere(atlas, best, readEveryCell, unitMilliseconds, onRegistered, cancellationToken);
                }
            }

            _log($"回り終えました。登録・更新した地点 {registered} 個（名前のある地点は全部で {atlas.NamedCount} 個）。「プロジェクトに保存」で残してください。");
            return registered;
        }

        /// <summary>今のマスでカーソルがマークに合わさっていれば札を読んで登録する。登録・更新したら 1。</summary>
        private int SurveyHere(MapAtlas atlas, Dictionary<string, double> best, bool readEveryCell, int unitMilliseconds, Action? onRegistered, CancellationToken cancellationToken)
        {
            Frame current = _manualFrame ?? Frame.Capture(_io, cancellationToken);
            DetectedIcon? mark = MapVision.DetectIcons(current.Bgr, _icons, ShiftArea, _options.IconMatchThreshold, _options.IconScales)
                .Where(icon => MapVision.Distance(icon.Center, Cursor) <= _options.CursorRingRadius)
                .OrderBy(icon => MapVision.Distance(icon.Center, Cursor))
                .Cast<DetectedIcon?>()
                .FirstOrDefault();
            if (mark is null && !readEveryCell)
            {
                _manualFrame = current;
                return 0;
            }

            string? name = ReadPopup(ref current, cancellationToken);
            _manualFrame = current;
            if (name is null)
            {
                return 0;
            }

            // マークそのものの座標（カーソルからのずれを 1 マスの量で割って足す）。
            Point2d markGrid = ManualGrid;
            if (mark is DetectedIcon found && atlas.GridPixelsX is double gx && atlas.GridPixelsY is double gy)
            {
                markGrid = RoundGrid(ManualGrid + new Point2d((found.Center.X - Cursor.X) / gx, (found.Center.Y - Cursor.Y) / gy));
            }

            string key = MapReference.NormalizeLabel(name);
            double distance = mark is DetectedIcon near ? MapVision.Distance(near.Center, Cursor) : _options.CursorRingRadius;
            if (best.ContainsKey(key))
            {
                // 前の行で登録したマークにまた来た: 登録した座標とのずれ（吸い寄せなどで溜まったもの）を直す。
                if (atlas.FindNamed(name) is { GridX: double kx, GridY: double ky })
                {
                    var gap = new Point2d(kx - markGrid.X, ky - markGrid.Y);
                    if (Math.Abs(gap.X) <= 1.5 && Math.Abs(gap.Y) <= 1.5 && (Math.Abs(gap.X) >= 0.2 || Math.Abs(gap.Y) >= 0.2))
                    {
                        ManualGrid = RoundGrid(ManualGrid + gap);
                        _log($"登録済みの「{name}」の座標に合わせて、今の座標を ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#}) に直しました。");
                    }
                }

                return 0;
            }

            best[key] = distance;
            _log($"札「{name}」が出ました。マークの座標は ({markGrid.X:0.#}, {markGrid.Y:0.#}) です（カーソルは ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#})）。");
            ManualRegister(atlas, name, GridRoute(markGrid, unitMilliseconds), markGrid);
            onRegistered?.Invoke();
            return 1;
        }

        /// <summary>(0, 0) から座標 grid までの道順（通常の時間で横→縦に 1 マスずつ）。着いた後は寄せと札で確かめる。</summary>
        public static List<MapStep> GridRoute(Point2d grid, int unitMilliseconds)
        {
            var route = new List<MapStep>();
            int stepsX = (int)Math.Round(grid.X);
            int stepsY = (int)Math.Round(grid.Y);
            for (int i = 0; i < Math.Abs(stepsX); i++)
            {
                route.Add(new MapStep { X = (byte)(stepsX > 0 ? 255 : 1), Y = 128, Milliseconds = unitMilliseconds });
            }

            for (int i = 0; i < Math.Abs(stepsY); i++)
            {
                route.Add(new MapStep { X = 128, Y = (byte)(stepsY > 0 ? 255 : 1), Milliseconds = unitMilliseconds });
            }

            return route;
        }

        /// <summary>1 マスで地図が動く量を覚える（大きく外れた値は使わない）。</summary>
        private static void LearnGridPixels(MapAtlas atlas, double? pixelsX, double? pixelsY)
        {
            static double? Blend(double? learned, double? measured)
            {
                if (measured is not double value || value < 3)
                {
                    return learned;
                }

                if (learned is not double old)
                {
                    return Math.Round(value, 2);
                }

                return value < old * 0.5 || value > old * 1.5 ? old : Math.Round(old * 0.8 + value * 0.2, 2);
            }

            atlas.GridPixelsX = Blend(atlas.GridPixelsX, pixelsX);
            atlas.GridPixelsY = Blend(atlas.GridPixelsY, pixelsY);
        }

        /// <summary>画素の移動量をマスに直す（1 マスの量をまだ覚えていなければ null）。</summary>
        private static Point2d? ToGrid(MapAtlas? atlas, Point2d delta)
        {
            double? px = atlas?.GridPixelsX ?? atlas?.GridPixelsY;
            double? py = atlas?.GridPixelsY ?? atlas?.GridPixelsX;
            return px is double gx && py is double gy ? new Point2d(delta.X / gx, delta.Y / gy) : null;
        }

        private static Point2d RoundGrid(Point2d grid) => new(Math.Round(grid.X, 1), Math.Round(grid.Y, 1));

        /// <summary>カーソルの近くのそらをとぶアイコンに寄せる（寄せた操作も道順に入り、座標は小数で動く）。</summary>
        public bool ManualSnap(MapAtlas? atlas, CancellationToken cancellationToken)
        {
            _namesAtlas = atlas ?? _namesAtlas;
            Frame current = _manualFrame ?? Frame.Capture(_io, cancellationToken);
            Point2d before = ManualPosition;
            var recording = new List<MapStep>();
            _recording = recording;
            try
            {
                bool snapped = SnapToNearbyIcon(ref current, null, cancellationToken);
                _manualFrame = current;
                ManualSteps.AddRange(recording);
                Point2d delta = ManualPosition - before;
                Point2d snapGrid = ToGrid(atlas, delta) ?? new Point2d();
                ManualGrid = RoundGrid(ManualGrid + snapGrid);
                _manualHistory.Push((recording.Count, snapGrid, delta));
                if (ToGrid(atlas, delta) is null && recording.Count > 0)
                {
                    _log("1 マスの量をまだ覚えていないので、寄せた分は座標に入れていません（通常の上下左右を 1 回動かすと覚えます）。");
                }

                _log(snapped ? $"アイコンに合わせました。座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#})。" : "カーソルの近くにそらをとぶアイコンが見つかりませんでした。");
                return snapped;
            }
            finally
            {
                _recording = null;
            }
        }

        /// <summary>今のカーソルの上に出ている札を読む。</summary>
        /// <summary>
        /// マップを開いた直後（縮尺を変える前）に、目的地がすぐ近くにあるか確かめる。今の位置の札を読み、
        /// 違えば左スティックを上下左右へ少し（nudgeMilliseconds）ずつ倒して札を読む（近くのアイコンにカーソルが吸いつく）。
        /// 目的地の札が出たらそのまま（カーソルは目的地の上）true。出なければ倒した分を戻して false。
        /// 町のすぐ外など、プレイヤーのアイコンが町のアイコンに重なる所では、地図と重ねる方法でカーソルの位置を見失いやすいため。
        /// </summary>
        public bool TryNearbyLabel(string destinationName, int nudgeMilliseconds, CancellationToken cancellationToken, bool diagonal = false)
        {
            if (_labels is null)
            {
                return false;
            }

            var nudges = new List<(byte X, byte Y, byte BackX, byte BackY, string Name)>
            {
                (0x80, 0x80, 0x80, 0x80, "今の位置"),
                (0xFF, 0x80, 0x00, 0x80, "右"),
                (0x00, 0x80, 0xFF, 0x80, "左"),
                (0x80, 0x00, 0x80, 0xFF, "上"),
                (0x80, 0xFF, 0x80, 0x00, "下")
            };
            if (diagonal)
            {
                nudges.AddRange(new (byte X, byte Y, byte BackX, byte BackY, string Name)[]
                {
                    (0xFF, 0x00, 0x00, 0xFF, "右上"),
                    (0x00, 0x00, 0xFF, 0xFF, "左上"),
                    (0xFF, 0xFF, 0x00, 0x00, "右下"),
                    (0x00, 0xFF, 0xFF, 0x00, "左下")
                });
            }

            Frame current = Frame.Capture(_io, cancellationToken);
            try
            {
                foreach (var nudge in nudges)
                {
                    bool moved = nudge.X != 0x80 || nudge.Y != 0x80;
                    if (moved)
                    {
                        _io.SetLeftStick(nudge.X, nudge.Y);
                        _io.Wait(nudgeMilliseconds, cancellationToken);
                        _io.Release();
                    }

                    string? label = ReadPopup(ref current, cancellationToken);
                    if (label is not null && MapNames.Same(label, destinationName))
                    {
                        _log($"近くに「{destinationName}」の札が出ました（{nudge.Name}）。このまま決定します。");
                        return true;
                    }

                    _log($"  {nudge.Name}: {(label is null ? "札なし" : $"札「{label}」")}");
                    if (moved)
                    {
                        _io.SetLeftStick(nudge.BackX, nudge.BackY);
                        _io.Wait(nudgeMilliseconds, cancellationToken);
                        _io.Release();
                        _io.Wait(200, cancellationToken);
                    }
                }
            }
            finally
            {
                current.Dispose();
            }

            return false;
        }

        public string? ManualReadName(CancellationToken cancellationToken)
        {
            if (_labels is null)
            {
                _log("文字認識が使えないので札は読めません。名前を手で入れてください。");
                return null;
            }

            Frame current = _manualFrame ?? Frame.Capture(_io, cancellationToken);
            string? name = ReadPopup(ref current, cancellationToken);
            _manualFrame = current;
            _log(name is null ? "札が出ていないか、読めませんでした。" : $"札は「{name}」です。");
            return name;
        }

        /// <summary>
        /// 今のカーソルの位置を、名前 name の地点として地図に登録する（近くのアイコンがあればそれを直し、無ければ足す）。
        /// 原点合わせの後なら、ここまでの操作を道順として覚える。登録したアイコンを返す。
        /// </summary>
        public MapIcon ManualRegister(MapAtlas atlas, string name) => ManualRegister(atlas, name, null);

        /// <summary>
        /// route を渡せば、それを (0, 0) からの道順として覚える（渡さなければリセット後の操作をそのまま）。
        /// grid を渡せば、それを座標として覚える（渡さなければ今のカーソルの座標）。
        /// </summary>
        public MapIcon ManualRegister(MapAtlas atlas, string name, List<MapStep>? route, Point2d? grid = null)
        {
            Point2d here = ManualPosition;
            MapIcon? icon = atlas.Icons.Where(existing => existing.DistanceTo(here.X, here.Y) <= 30).MinBy(existing => existing.DistanceTo(here.X, here.Y));
            if (icon is null)
            {
                icon = new MapIcon { Id = atlas.Icons.Count == 0 ? 1 : atlas.Icons.Max(existing => existing.Id) + 1, Kind = "manual", Seen = 1 };
                atlas.Icons.Add(icon);
            }

            // 同じ名前の別のアイコンがあれば、名前を外す（名前は 1 か所だけ）。
            foreach (MapIcon other in atlas.Icons.Where(other => other != icon && other.Name is not null && MapReference.NormalizeLabel(other.Name) == MapReference.NormalizeLabel(name)))
            {
                other.Name = null;
                other.RouteFromOrigin = null;
            }

            icon.X = Math.Round(here.X, 1);
            icon.Y = Math.Round(here.Y, 1);
            icon.Block = atlas.BlockOf(here.X, here.Y);
            icon.Name = name.Trim();
            icon.RouteFromOrigin = route ?? (ManualOriginKnown && ManualSteps.Count > 0 ? new List<MapStep>(ManualSteps) : icon.RouteFromOrigin);
            if (ManualOriginKnown)
            {
                icon.GridX = (grid ?? ManualGrid).X;
                icon.GridY = (grid ?? ManualGrid).Y;
            }

            _log($"登録しました: {icon}" + (ManualOriginKnown ? $"（(0, 0) からの道順 {icon.RouteFromOrigin?.Count ?? 0} 回の操作）" : "（座標リセットの前なので座標と道順は覚えていません）"));
            return icon;
        }

        /// <summary>
        /// 地図全体（横 width・縦 height マス）を画面 1 枚分ずつ回り、画面に見えるそらをとぶのマークのうち、
        /// 登録済みの地点から離れている（未登録の）ものへ動いて札を読み、地点一覧にある名前なら地図に足す。
        /// 登録済みのマークに寄ったときは、その地点の座標で今の座標を直す（ずれをためない）。
        /// 始める前に、近くのマークの札で今の座標を合わせる。見つけて足した地点の名前を返す。
        /// </summary>
        public List<string> ManualFindUnregistered(
            MapAtlas atlas, int width, int height, int unitMilliseconds, int longMilliseconds, Action? onRegistered, CancellationToken cancellationToken)
        {
            RequireIcons();
            _namesAtlas = atlas;
            if (atlas.GridPixelsX is not double gx || atlas.GridPixelsY is not double gy)
            {
                throw new NavigationException("1 マスの量をまだ覚えていません。地図作成で通常の上下左右を 1 回動かしてください。");
            }

            if (_labels is null)
            {
                throw new NavigationException("文字認識が使えないので札を読めません。");
            }

            _manualFrame?.Dispose();
            Frame fresh = Frame.Capture(_io, cancellationToken);
            WakeCursor(ref fresh, cancellationToken);
            _manualFrame = fresh;
            CalibrateCursor(_manualFrame);
            ManualSteps.Clear();
            _manualHistory.Clear();
            _escapeRounds.Clear();

            // 今の座標を、近くの登録済みのマークの札で合わせる。
            string? first = ReadNameNearHere(atlas, unitMilliseconds, longMilliseconds, cancellationToken);
            if (first is not null && atlas.FindNamed(first) is { GridX: double fx, GridY: double fy })
            {
                ManualGrid = new Point2d(fx, fy);
                ManualOriginKnown = true;
                _log($"札は「{first}」なので、今は座標 ({fx:0.#}, {fy:0.#}) です。ここから探し始めます。");
            }
            else if (!ManualOriginKnown)
            {
                throw new NavigationException("今の座標が分かりません。登録済みの地点のマークの近くにカーソルを置いてから始めてください。");
            }

            Point2d? Registered(Point2d grid, double within) =>
                atlas.Icons.Where(icon => icon.GridX is not null && icon.GridY is not null && !string.IsNullOrWhiteSpace(icon.Name))
                    .Select(icon => new Point2d(icon.GridX!.Value, icon.GridY!.Value))
                    .Where(known => Distance(known, grid) <= within)
                    .Cast<Point2d?>()
                    .FirstOrDefault();

            var added = new List<string>();
            var visited = new List<Point2d>();
            var unreadable = new List<Point2d>();
            // 画面 1 枚に見える広さの 6 割ずつ進む（見落としが無いよう少し重ねる）。
            int stepX = Math.Max(4, (int)(_options.ShiftWidth * 0.6 / gx));
            int stepY = Math.Max(3, (int)(_options.ShiftHeight * 0.6 / gy));
            var stops = new List<Point2d>();
            bool forward = true;
            for (int y = stepY / 2; y <= height + stepY / 2; y += stepY)
            {
                var row = new List<Point2d>();
                for (int x = stepX / 2; x <= width + stepX / 2; x += stepX)
                {
                    row.Add(new Point2d(Math.Min(x, width), Math.Min(y, height)));
                }

                if (!forward)
                {
                    row.Reverse();
                }

                stops.AddRange(row);
                forward = !forward;
            }

            // 今いる所から近い順に回り始める（遠回りしない）。
            int start = stops.Select((stop, index) => (stop, index)).MinBy(item => Distance(item.stop, ManualGrid)).index;
            stops = stops.Skip(start).Concat(stops.Take(start)).ToList();
            _log($"画面 1 枚ずつ（横 {stepX}・縦 {stepY} マスおき）{stops.Count} か所を回って、未登録のマークを探します。");

            for (int i = 0; i < stops.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Point2d stop = stops[i];
                _log($"[{i + 1}/{stops.Count}] 座標 ({stop.X:0}, {stop.Y:0}) へ動いて、見えるマークを確かめます。");
                if (!ManualGoToGrid(atlas, stop, unitMilliseconds, longMilliseconds, cancellationToken))
                {
                    _log("ここまで動けなかったので、次へ進みます。");
                }

                Frame frame = _manualFrame ?? Frame.Capture(_io, cancellationToken);
                _manualFrame = frame;
                Point2d here = ManualGrid;
                List<Point2d> candidates = Detect(frame)
                    .Select(icon => here + new Point2d((icon.Center.X - Cursor.X) / gx, (icon.Center.Y - Cursor.Y) / gy))
                    .Where(grid => grid.X >= -1 && grid.Y >= -1 && grid.X <= width + 1 && grid.Y <= height + 1)
                    .Where(grid => Registered(grid, 2.0) is null)
                    .Where(grid => visited.All(done => Distance(done, grid) > 1.5))
                    .OrderBy(grid => Distance(grid, here))
                    .ToList();
                foreach (Point2d mark in candidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (visited.Any(done => Distance(done, mark) <= 1.5) || Registered(mark, 2.0) is not null)
                    {
                        continue;
                    }

                    visited.Add(mark);
                    _log($"未登録らしいマーク（座標 ({mark.X:0.#}, {mark.Y:0.#}) 付近）へ動いて札を読みます。");
                    ManualGoToGrid(atlas, mark, unitMilliseconds, longMilliseconds, cancellationToken);
                    Frame current = _manualFrame ?? Frame.Capture(_io, cancellationToken);
                    Point2d before = ManualPosition;
                    SnapToNearbyIcon(ref current, null, cancellationToken);
                    if (ToGrid(atlas, ManualPosition - before) is Point2d snapped)
                    {
                        ManualGrid = RoundGrid(ManualGrid + snapped);
                    }

                    string? name = ReadPopup(ref current, cancellationToken);
                    _manualFrame = current;
                    if (name is null || !_lastPopupKnown)
                    {
                        _log(name is null ? "札を読めませんでした。" : $"札「{name}」は地点一覧に無い名前なので、登録しません。");
                        unreadable.Add(ManualGrid);
                        continue;
                    }

                    if (atlas.FindNamed(name) is { GridX: double kx, GridY: double ky })
                    {
                        // 登録済みの地点だった（地図の座標が離れている）。その地点の座標で今の座標を直す。
                        _log($"札は登録済みの「{name}」でした（地図の座標 ({kx:0.#}, {ky:0.#})、ここは ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#}) の見込み）。今の座標を地図の座標に合わせます。");
                        ManualGrid = new Point2d(kx, ky);
                        continue;
                    }

                    // 新しい地点として足す（近くの登録済みのアイコンを書き換えないよう、必ず新しく作る）。
                    Point2d position = ManualPosition;
                    var icon = new MapIcon
                    {
                        Id = atlas.Icons.Count == 0 ? 1 : atlas.Icons.Max(existing => existing.Id) + 1,
                        Kind = "manual",
                        Seen = 1,
                        X = Math.Round(position.X, 1),
                        Y = Math.Round(position.Y, 1),
                        Block = atlas.BlockOf(position.X, position.Y),
                        Name = name.Trim(),
                        GridX = ManualGrid.X,
                        GridY = ManualGrid.Y,
                    };
                    atlas.Icons.Add(icon);
                    added.Add(icon.Name);
                    _log($"見つけて登録しました: 「{icon.Name}」座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#})。");
                    onRegistered?.Invoke();
                }
            }

            _log($"探し終わりました。新しく登録した地点 {added.Count} か所" + (added.Count > 0 ? $": {string.Join("、", added)}" : "") +
                 (unreadable.Count > 0 ? $"。札を読めなかったマーク {unreadable.Count} か所: {string.Join(" ", unreadable.Select(g => $"({g.X:0.#}, {g.Y:0.#})"))}" : "") + "。");
            return added;
        }

        /// <summary>マップを開き直したり縮尺を変えたりした後に、手動の操作で使う画面を取り直す（座標はそのまま）。</summary>
        public void ManualRefreshFrame(CancellationToken cancellationToken)
        {
            _manualFrame?.Dispose();
            Frame fresh = Frame.Capture(_io, cancellationToken);
            WakeCursor(ref fresh, cancellationToken);
            _manualFrame = fresh;
        }

        /// <summary>覚えた道順で icon に着いた後、そこから手動の操作を続ける（座標と道順は icon のものを引き継ぐ）。</summary>
        public void ManualContinueAt(MapIcon icon, CancellationToken cancellationToken)
        {
            _manualFrame?.Dispose();
            _manualFrame = Frame.Capture(_io, cancellationToken);
            ManualSteps.Clear();
            _manualHistory.Clear();
            if (icon.GridX is double gx && icon.GridY is double gy && icon.RouteFromOrigin is { Count: > 0 } route)
            {
                ManualSteps.AddRange(route);
                ManualGrid = new Point2d(gx, gy);
                ManualOriginKnown = true;
            }
            else
            {
                ManualOriginKnown = false;
            }
        }

        /// <summary>手動の操作を終える。</summary>
        public void ManualEnd()
        {
            _manualFrame?.Dispose();
            _manualFrame = null;
        }

        /// <summary>今の画面が地図のどこかを、地図の縮小画像で探す。分からなければ左上で原点を合わせる。</summary>
        private void LocateOnAtlas(MapAtlas atlas, ref Frame current, CancellationToken cancellationToken)
        {
            _overview?.Dispose();
            _overview = DecodeOverview(atlas);
            _overviewScale = Math.Max(1, atlas.Scale);
            if (!_overview.Empty())
            {
                (Point2d view, double score) = MapVision.Localize(_overview, current.Gray, ShiftArea, CursorExclude, atlas.Scale);
                if (score >= _options.LocalizeThreshold + 0.1)
                {
                    _view = view;
                    _log($"今のカーソルは地図の ({Cursor.X + view.X:F0}, {Cursor.Y + view.Y:F0}) です（一致度 {score:F2}）。");
                    return;
                }

                _log($"今の画面が地図のどこかはっきりしません（一致度 {score:F2}）。");
            }

            if (atlas.CornerViewX is null)
            {
                throw new NavigationException("この地図には原点（左上）の情報がありません。「▶ 地図を作る」で作り直してください。");
            }

            GoToOrigin(atlas, ref current, cancellationToken);
        }

        /// <summary>地図座標 position のアイコンへカーソルを動かし、輪の中に入るよう寄せる。着いたら true。</summary>
        private bool MoveToAtlasIcon(Point2d position, ref Frame current, CancellationToken cancellationToken)
        {
            bool moved = MoveCursorTo(position, ref current, cancellationToken, allowRetarget: false);
            bool snapped = SnapToNearbyIcon(ref current, position - _view, cancellationToken);
            return moved || snapped;
        }

        /// <summary>
        /// 地図のアイコンに順にカーソルを合わせ、札の名前を読んで地図に書き込む（地図作成の仕上げ）。
        /// マップは開いて縮尺をそろえた状態で呼ぶ。読めた数を返す。
        /// </summary>
        public int NameAtlasIcons(MapAtlas atlas, CancellationToken cancellationToken, bool onlyMissing = false)
        {
            RequireIcons();
            if (_labels is null)
            {
                throw new NavigationException("札の文字を読めません（Windows の日本語の文字認識が入っているか確かめてください）。");
            }

            Frame current = Frame.Capture(_io, cancellationToken);
            try
            {
                LocateOnAtlas(atlas, ref current, cancellationToken);
                // 行ごとに左右へ往復する順で回る（移動が短くなる）。
                double band = ShiftArea.Height * 0.5;
                List<MapIcon> order = atlas.Icons
                    .Where(icon => !onlyMissing || string.IsNullOrWhiteSpace(icon.Name))
                    .GroupBy(icon => (int)(icon.Y / band))
                    .OrderBy(group => group.Key)
                    .SelectMany(group => group.Key % 2 == 0 ? group.OrderBy(icon => icon.X) : group.OrderByDescending(icon => icon.X))
                    .ToList();
                int named = 0;
                int misses = 0;
                foreach (MapIcon icon in order)
                {
                    var position = new Point2d(icon.X, icon.Y);
                    string? name = MoveToAtlasIcon(position, ref current, cancellationToken) ? ReadPopup(ref current, cancellationToken) : null;
                    if (name is null)
                    {
                        _log($"{icon}: 札を読めませんでした。");
                        if (++misses >= 3)
                        {
                            // 続けて読めないのは位置がずれているから。原点を合わせ直す。
                            LocateOnAtlas(atlas, ref current, cancellationToken);
                            misses = 0;
                        }

                        continue;
                    }

                    misses = 0;
                    // 札は輪の中のアイコンのもの。アイコンの位置で地図の位置ずれも直しておく。
                    _view = position - Cursor;
                    icon.Name = name;
                    named++;
                    _log($"{icon}: 札は「{name}」。");
                }

                _log($"札の名前を {named}/{order.Count} 個読みました。");
                return named;
            }
            finally
            {
                current.Dispose();
                _overview?.Dispose();
                _overview = null;
            }
        }

        /// <summary>
        /// 札の名前を読んだ地図（MapAtlas）を使って、名前が destinationName のアイコンへカーソルを合わせる。
        /// 地図の縮小画像（分からなければ左上の原点合わせ）で今の位置を決め、目的地の座標へ動かして札で確かめる。
        /// 違う名前の札なら、その名前の地図の座標で位置を直してやり直す。
        /// </summary>
        public double AlignByAtlasName(MapAtlas atlas, string destinationName, CancellationToken cancellationToken)
        {
            _namesAtlas = atlas;
            RequireIcons();
            MapIcon target = atlas.FindNamed(destinationName)
                ?? throw new NavigationException($"地図に「{destinationName}」という名前のアイコンがありません。");
            Frame current = Frame.Capture(_io, cancellationToken);
            try
            {
                WakeCursor(ref current, cancellationToken);
                CalibrateCursor(current);
                var position = new Point2d(target.X, target.Y);
                if (target is { GridX: not null, GridY: not null } && atlas is { GridPixelsX: not null, GridPixelsY: not null } && _labels is not null)
                {
                    // 今のカーソルから: 近くのマークの札で今の座標（マス）を知り、そこから 1 マスずつ目的地へ動かす。
                    _manualFrame = current;
                    try
                    {
                        if (AlignByGridFromHere(atlas, target, destinationName, cancellationToken))
                        {
                            return 1.0;
                        }
                    }
                    finally
                    {
                        current = _manualFrame ?? Frame.Capture(_io, cancellationToken);
                        _manualFrame = null;
                    }

                    _log("今のカーソルからは合わせられなかったので、左上の原点から向かいます。");
                }

                if (target.RouteFromOrigin is { Count: > 0 } route && atlas.CornerViewX is not null && _labels is not null)
                {
                    // 覚えた道順: 原点合わせの後、前に着いたときと同じ操作を流す。
                    GoToOrigin(atlas, ref current, cancellationToken);
                    _log($"「{destinationName}」は覚えた道順（{route.Count} 回の操作）で向かいます。");
                    ReplaySteps(route, ref current, cancellationToken);
                    SnapToNearbyIcon(ref current, position - _view, cancellationToken);
                    string? arrived = ReadPopup(ref current, cancellationToken);
                    if (arrived is not null && MapReference.NamesMatch(arrived, destinationName))
                    {
                        _log($"札は「{arrived}」です。覚えた道順で目的地に着きました。");
                        return 1.0;
                    }

                    _log($"覚えた道順では目的地の札になりませんでした（札: {arrived ?? "なし"}）。座標で合わせ直し、道順を覚え直します。");
                    if (arrived is not null && atlas.FindNamed(arrived) is { } there)
                    {
                        _view = new Point2d(there.X, there.Y) - Cursor;
                    }
                }

                bool fromOrigin = false;
                if (atlas.CornerViewX is not null)
                {
                    // 左上の原点から向かい、操作を記録して道順として覚える。
                    GoToOrigin(atlas, ref current, cancellationToken);
                    _recording = new List<MapStep>();
                    fromOrigin = true;
                }
                else
                {
                    LocateOnAtlas(atlas, ref current, cancellationToken);
                }

                Point2d? lookup(string name) => atlas.FindNamed(name) is { } known ? new Point2d(known.X, known.Y) : null;
                _log($"「{destinationName}」（{target}）へカーソルを動かします。");
                bool originTried = false;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    MoveToAtlasIcon(position, ref current, cancellationToken);
                    if (_labels is null)
                    {
                        _log("札を読めないので、地図の座標で合わせたまま決定します。");
                        return 1.0;
                    }

                    string? name = ReadPopup(ref current, cancellationToken);
                    if (name is not null && MapReference.NamesMatch(name, destinationName))
                    {
                        _log($"札は「{name}」です。目的地に合いました。");
                        if (fromOrigin && _recording is { Count: > 0 })
                        {
                            target.RouteFromOrigin = _recording;
                            _log($"原点からの道順（{_recording.Count} 回の操作）を覚えました。次からはこの道順で向かいます（「プロジェクトに保存」で残ります）。");
                        }

                        return 1.0;
                    }

                    if (name is not null && lookup(name) is Point2d known)
                    {
                        _view = known - Cursor;
                        _log($"札は「{name}」でした。地図の ({known.X:F0}, {known.Y:F0}) にいたので、そこから向かい直します。");
                        continue;
                    }

                    if (name is null && RelocalizeByNearbyName(ref current, lookup, cancellationToken))
                    {
                        continue;
                    }

                    if (originTried)
                    {
                        break;
                    }

                    originTried = true;
                    if (atlas.CornerViewX is not null)
                    {
                        _recording = null;
                        GoToOrigin(atlas, ref current, cancellationToken);
                        _recording = new List<MapStep>();
                        fromOrigin = true;
                    }
                }

                throw new NavigationException($"「{destinationName}」のアイコンにカーソルを合わせられませんでした（札で確かめられませんでした）。");
            }
            finally
            {
                _recording = null;
                current.Dispose();
                _overview?.Dispose();
                _overview = null;
                _learning?.Save();
            }
        }

        /// <summary>
        /// 地図作成の画面用: 今のカーソルから、名前 destinationName の地点へ 1 マスずつ向かう（原点合わせをしない）。
        /// 着いたら、その地点の座標から手動の操作を続けられる。合えば true。
        /// </summary>
        public bool AlignFromHere(MapAtlas atlas, string destinationName, CancellationToken cancellationToken)
        {
            _namesAtlas = atlas;
            LastAlignName = null;
            LastAlignFailure = null;
            LastAlignSuggestion = null;
            _escapeRounds.Clear();
            RequireIcons();
            MapIcon target = atlas.FindNamed(destinationName)
                ?? throw new NavigationException($"地図に「{destinationName}」という名前の地点がありません。");
            if (target.GridX is null || target.GridY is null)
            {
                throw new NavigationException($"「{destinationName}」にマスの座標がありません。一覧で X・Y を入れてください。");
            }

            if (atlas.GridPixelsX is null || atlas.GridPixelsY is null)
            {
                throw new NavigationException("1 マスの量をまだ覚えていません。地図作成で通常の上下左右を 1 回動かしてください。");
            }

            if (_labels is null)
            {
                throw new NavigationException("文字認識が使えないので札を読めません。");
            }

            // マップを開き直したかもしれないので、画面を取り直す。
            _manualFrame?.Dispose();
            Frame fresh = Frame.Capture(_io, cancellationToken);
            WakeCursor(ref fresh, cancellationToken);
            _manualFrame = fresh;
            CalibrateCursor(_manualFrame);
            ManualSteps.Clear();
            _manualHistory.Clear();
            bool arrived = AlignByGridFromHere(atlas, target, destinationName, cancellationToken);
            if (arrived)
            {
                ManualGrid = new Point2d(target.GridX.Value, target.GridY.Value);
                ManualOriginKnown = true;
            }
            else
            {
                _log($"「{destinationName}」に合わせられませんでした。");
            }

            // 現在地から動いたので、(0, 0) からの道順は分からない。
            ManualSteps.Clear();
            return arrived;
        }

        /// <summary>
        /// 今のカーソルの位置から目的地へ向かう（原点合わせをしない）。
        /// 1. カーソルの近くのそらをとぶマークに寄せて札を読み、地図データのその地点の座標（マス）を今の座標にする
        ///    （近くに無ければ、画面に見える一番近いマークへ 1 マスずつ動いてから読む）。
        /// 2. 目的地の座標まで 1 マスずつ動かし（ロックされたら長めで抜け出す）、寄せて札で確かめる。
        /// 3. 違う名前の札なら、その地点の座標で今の座標を直して向かい直す。合えば true、手がかりが無ければ false。
        /// </summary>
        private bool AlignByGridFromHere(MapAtlas atlas, MapIcon target, string destinationName, CancellationToken cancellationToken)
        {
            int unit = Math.Max(1, atlas.GridStepMilliseconds);
            int longMilliseconds = unit * 2;
            var targetGrid = new Point2d(target.GridX!.Value, target.GridY!.Value);
            bool knownBefore = ManualOriginKnown;
            string? name = ReadNameNearHere(atlas, unit, longMilliseconds, cancellationToken);
            _movedSinceName = new Point2d();
            if (name is null || atlas.FindNamed(name) is not { GridX: not null, GridY: not null })
            {
                if (!knownBefore)
                {
                    LastAlignFailure = name is null
                        ? "動く前に、近くのマークの札を読めず、今の座標が分からなかった"
                        : $"動く前に読んだ札「{name}」の地点が地図に無いので、今の座標が分からなかった";
                    return false;
                }

                // 前の地点から数えてきた座標を、そのまま今の座標として使う（札の地点が地図に無い・札が読めないとき）。
                _log(name is null
                    ? $"近くの札を読めないので、前の地点から数えた座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#}) から向かいます。"
                    : $"札「{name}」の地点は地図に無いので、前の地点から数えた座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#}) から向かいます。");
                name = FallbackHere;
            }

            string? wrongPlace = null;
            bool stuck = false;
            bool blockedAtSea = false;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (name != FallbackHere)
                {
                    LastAlignName = name;
                }

                if (name is null)
                {
                    LastAlignFailure = blockedAtSea
                        ? "海の上でカーソルが動けなくなった（画面が変わらない）。その後、札も読めなかった"
                        : stuck
                        ? "ロックから抜け出せず、目的地まで動かせなかった（その後、札も読めなかった）"
                        : "目的地の座標・近くに見えたマーク・周り 1 マスのどこでも、目的地の札が出なかった（座標が大きくずれている・マークを見つけられない）";
                    return false;
                }

                if (name == FallbackHere)
                {
                    stuck = !ManualGoToGrid(atlas, targetGrid, unit, longMilliseconds, cancellationToken, destinationName);
                    if (ArrivedByLabel is string fallbackArrived)
                    {
                        LastAlignName = fallbackArrived;
                        LastAlignFailure = null;
                        return true;
                    }

                    name = ReadKnownNameAround(atlas, targetGrid, destinationName, unit, longMilliseconds, cancellationToken);
                    continue;
                }

                if (MapReference.NamesMatch(name, destinationName))
                {
                    _log($"札は「{name}」です。目的地に合いました。");
                    LastAlignFailure = null;
                    return true;
                }

                if (atlas.FindNamed(name) is not { GridX: double kx, GridY: double ky })
                {
                    _log($"札は「{name}」でしたが、地図データに座標がありません。");
                    LastAlignFailure = $"札「{name}」の地点が地図に無いので、今の座標が分からなかった";
                    return false;
                }

                if (attempt > 0)
                {
                    wrongPlace = name;
                }

                ManualGrid = RoundGrid(new Point2d(kx, ky) + _movedSinceName);
                ManualOriginKnown = true;
                string moved = _movedSinceName == new Point2d() ? "" : "そこから動いた分を足して、";
                _movedSinceName = new Point2d();
                _log($"札は「{name}」なので、{moved}今は座標 ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#}) です。「{destinationName}」の ({targetGrid.X:0.#}, {targetGrid.Y:0.#}) へ 1 マスずつ動かします。");
                LastMoveBlocked = false;
                stuck = !ManualGoToGrid(atlas, targetGrid, unit, longMilliseconds, cancellationToken, destinationName);
                if (ArrivedByLabel is string arrivedLabel)
                {
                    if (Distance(ManualGrid, targetGrid) is > 0.3 and <= 3)
                    {
                        LastAlignSuggestion = ManualGrid;
                    }

                    LastAlignName = arrivedLabel;
                    LastAlignFailure = null;
                    return true;
                }

                if (stuck)
                {
                    _log(LastMoveBlocked ? "海の上でカーソルが動けなくなり、目的地まで動かせませんでした。" : "ロックから抜け出せず、目的地まで動かせませんでした。");
                    blockedAtSea |= LastMoveBlocked;
                }

                name = ReadKnownNameAround(atlas, targetGrid, destinationName, unit, longMilliseconds, cancellationToken);
            }

            LastAlignName = name == FallbackHere ? null : name;
            LastAlignFailure = wrongPlace is not null
                ? $"目的地の座標に何度行っても、別の地点「{wrongPlace}」の札が出た（目的地か「{wrongPlace}」の座標がずれている見込み）"
                : "4 回向かい直しても合わなかった";
            return false;
        }

        /// <summary>
        /// 目的地の座標に着いた後、マークに寄せて札を読む。知っている名前が読めなければ、周り 1 マス（目的地に近い順に 8 か所）を
        /// 1 か所ずつ動いて寄せて読む。目的地の札が読めたらすぐ返す。知っている名前が 1 つも読めなければ null。
        /// 別の地点の札を返すときは、それを読んだ後に動いた量を _movedSinceName に入れる。
        /// </summary>
        private string? ReadKnownNameAround(MapAtlas atlas, Point2d targetGrid, string destinationName, int unit, int longMilliseconds, CancellationToken cancellationToken)
        {
            // 寄せた分（地図が動いた量）も座標に足す（目的地の座標のずれを測るため）。
            void AddMoved(Point2d before)
            {
                if (ToGrid(atlas, ManualPosition - before) is Point2d moved)
                {
                    ManualGrid = RoundGrid(ManualGrid + moved);
                }
            }

            string? ReadHere(Point2d? prefer = null, double? radius = null)
            {
                Frame current = _manualFrame ?? Frame.Capture(_io, cancellationToken);
                Point2d before = ManualPosition;
                SnapToNearbyIcon(ref current, prefer, cancellationToken, radius);
                AddMoved(before);
                string? read = ReadPopup(ref current, cancellationToken);
                _manualFrame = current;
                if (read is not null && !_lastPopupKnown)
                {
                    // 地名（エリア名など）を読んだだけ。そらをとぶの札ではない。
                    _log($"「{read}」はそらをとぶの札ではなさそうです。");
                    return null;
                }

                return read;
            }

            string? Accept(string? name, string where)
            {
                if (name is not null && MapReference.NamesMatch(name, destinationName))
                {
                    if (Distance(ManualGrid, targetGrid) is > 0.3 and <= 3)
                    {
                        LastAlignSuggestion = ManualGrid;
                        _log($"{where}で札「{name}」が出ました。地図の座標 ({targetGrid.X:0.#}, {targetGrid.Y:0.#}) より、ここ ({ManualGrid.X:0.#}, {ManualGrid.Y:0.#}) の方が合っていそうです。");
                    }

                    return name;
                }

                return null;
            }

            string? other = null;
            Point2d otherGrid = default, otherCorrection = default;
            void Remember(string? name)
            {
                // 地図に座標の無い名前（地点一覧にだけある名前）は、今の場所の手がかりにならない。
                // 最後に読んだものを使う（読んだ後に動いた量が少ないほど、今の座標が正しい）。
                if (name is not null && atlas.FindNamed(name) is { GridX: not null, GridY: not null })
                {
                    other = name;
                    otherGrid = ManualGrid;
                    otherCorrection = _gridCorrection;
                }
            }

            string? name = ReadHere();
            if (Accept(name, "目的地の座標") is string here)
            {
                return here;
            }

            Remember(name);

            // 画面に見えているそらをとぶのマークのうち、目的地の座標から 3 マス以内のものへ、見ながら直接寄せる
            // （1 マスずつ動かすより速く、途中のアイコンに吸い付きにくい。座標が少しずれていても見つかる）。
            if (atlas is { GridPixelsX: double gx, GridPixelsY: double gy })
            {
                var tried = new List<Point2d>();
                for (int i = 0; i < 3; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Frame frame = _manualFrame ?? Frame.Capture(_io, cancellationToken);
                    _manualFrame = frame;
                    Point2d gap = targetGrid - ManualGrid;
                    Point2d expected = Cursor + new Point2d(gap.X * gx, gap.Y * gy);
                    double reach = 3 * Math.Max(gx, gy);
                    Point2d GridOf(DetectedIcon icon) => ManualGrid + new Point2d((icon.Center.X - Cursor.X) / gx, (icon.Center.Y - Cursor.Y) / gy);
                    DetectedIcon? mark = Detect(frame)
                        .Where(icon => MapVision.Distance(icon.Center, expected) <= reach && MapVision.Distance(icon.Center, Cursor) > _options.Tolerance)
                        .Where(icon => tried.All(done => Distance(done, GridOf(icon)) > 0.7))
                        .OrderBy(icon => MapVision.Distance(icon.Center, expected))
                        .Cast<DetectedIcon?>()
                        .FirstOrDefault();
                    if (mark is not DetectedIcon found)
                    {
                        break;
                    }

                    tried.Add(GridOf(found));
                    _log($"目的地の近くに見えるマーク（画面の ({found.Center.X:F0}, {found.Center.Y:F0})）へ直接寄せます。");
                    name = ReadHere(found.Center, MapVision.Distance(found.Center, Cursor) + 30);
                    if (Accept(name, "見えていたマーク") is string seen)
                    {
                        return seen;
                    }

                    Remember(name);
                }
            }

            _log("目的地の座標で札が出ないので、周り 1 マスを探します。");
            var offsets = new (int X, int Y)[] { (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (-1, 1), (1, -1), (-1, -1) };
            foreach ((int ox, int oy) in offsets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ManualGoToGrid(atlas, targetGrid + new Point2d(ox, oy), unit, longMilliseconds, cancellationToken, destinationName))
                {
                    continue;
                }

                if (Accept(ArrivedByLabel, "周りを探す途中") is string onTheWay)
                {
                    return onTheWay;
                }

                name = ReadHere();
                if (Accept(name, $"目的地の座標から ({ox}, {oy}) マスずれた所") is string found)
                {
                    return found;
                }

                Remember(name);
            }

            _movedSinceName = other is null ? new Point2d() : ManualGrid - otherGrid - (_gridCorrection - otherCorrection);
            return other;
        }

        /// <summary>カーソルの近くのマークに寄せて札を読む。近くに無ければ、画面に見える一番近いマークへ 1 マスずつ動いてから読む。</summary>
        private string? ReadNameNearHere(MapAtlas atlas, int unit, int longMilliseconds, CancellationToken cancellationToken)
        {
            Frame current = _manualFrame ?? Frame.Capture(_io, cancellationToken);
            // もうマークの上にいる（前の地点に合わせた後など）と、マークがカーソルに隠れて見つからないことがある。先にそのまま札を読む。
            if (LockIconUnderCursor(current) || IconUnderCursor(current))
            {
                string? here = ReadPopup(ref current, cancellationToken);
                if (here is not null && _lastPopupKnown)
                {
                    _manualFrame = current;
                    return here;
                }
            }

            bool snapped = SnapToNearbyIcon(ref current, null, cancellationToken);
            if (!snapped && atlas.GridPixelsX is double gx && atlas.GridPixelsY is double gy &&
                Detect(current).OrderBy(icon => MapVision.Distance(icon.Center, Cursor)).Cast<DetectedIcon?>().FirstOrDefault() is DetectedIcon nearest)
            {
                // 見えたマークのところまでマスで動く（今の座標は前の地点から数えたものをそのまま使う）。
                _manualFrame = current;
                var offset = new Point2d((nearest.Center.X - Cursor.X) / gx, (nearest.Center.Y - Cursor.Y) / gy);
                _log("カーソルの近くにマークが無いので、画面に見える一番近いマークへ動いてから札を読みます。");
                ManualGoToGrid(atlas, RoundGrid(ManualGrid + offset), unit, longMilliseconds, cancellationToken);
                current = _manualFrame ?? Frame.Capture(_io, cancellationToken);
                snapped = SnapToNearbyIcon(ref current, null, cancellationToken);
            }

            // 寄せられなかったときも、マークの上なら札が出ているので読んでみる（知っている名前のときだけ使う）。
            string? name = ReadPopup(ref current, cancellationToken);
            if (!snapped && !_lastPopupKnown)
            {
                name = null;
            }

            _manualFrame = current;
            if (name is null)
            {
                _log("近くのマークの札を読めませんでした。");
            }

            return name;
        }

        private List<(Point2d Position, string Label)> BuildCandidates(MapDestination destination, MapAtlas? atlas, Frame current)
        {
            int limit = Math.Max(1, _options.MaxCandidates);
            if (atlas is not null && atlas.Icons.Count > 0 && destination.HasMapPosition)
            {
                Mat overview = DecodeOverview(atlas);
                if (!overview.Empty())
                {
                    (Point2d view, double score) = MapVision.Localize(overview, current.Gray, ShiftArea, CursorExclude, atlas.Scale);
                    if (score >= _options.LocalizeThreshold)
                    {
                        _view = view;
                        _overview?.Dispose();
                        _overview = overview;
                        _overviewScale = Math.Max(1, atlas.Scale);
                        double targetX = destination.MapX!.Value;
                        double targetY = destination.MapY!.Value;
                        _log($"今の画面は地図の ({view.X + Cursor.X:F0}, {view.Y + Cursor.Y:F0}) 付近です（一致度 {score:F2}）。" +
                             $"目的地は ({targetX:F0}, {targetY:F0}) ブロック{atlas.BlockOf(targetX, targetY)}。");
                        MapIcon? linked = atlas.FindIcon(destination.IconId);
                        return atlas.Icons
                            .OrderBy(icon => icon == linked ? -1 : icon.DistanceTo(targetX, targetY))
                            .Take(limit)
                            .Select(icon => (new Point2d(icon.X, icon.Y), $"アイコン#{icon.Id}（ブロック{icon.Block}）"))
                            .ToList();
                    }

                    _log($"今の画面が地図のどこか分かりませんでした（一致度 {score:F2} < {_options.LocalizeThreshold:F2}）。画面に見えるアイコンから探します。");
                }

                overview.Dispose();
            }
            else
            {
                _log(atlas is null || atlas.Icons.Count == 0
                    ? "地図がまだ無いので、画面に見えるアイコンをカーソルに近い順に確かめます。"
                    : $"「{destination.Name}」は地図と紐付いていないので、画面に見えるアイコンをカーソルに近い順に確かめます。");
            }

            _view = new Point2d();
            List<DetectedIcon> visible = Detect(current);
            if (visible.Count == 0)
            {
                throw new NavigationException(
                    "画面にそらをとぶアイコンが見つかりません。縮尺そろえを確かめるか、先に「地図を作る」で地図を作ってください。");
            }

            return visible
                .OrderBy(icon => MapVision.Distance(icon.Center, Cursor))
                .Take(limit)
                .Select(icon => (icon.Center, $"画面の ({icon.Center.X:F0}, {icon.Center.Y:F0}) のアイコン"))
                .ToList();
        }

        /// <summary>
        /// 地図座標 target のアイコンへカーソルを合わせる。アイコンが見えている間はその位置を正として追いかけ、
        /// カーソルの下に隠れたら動いた量から位置を見積もる。合えば true、予定の場所にアイコンが無ければ false。
        /// </summary>
        private bool MoveCursorTo(Point2d target, ref Frame current, CancellationToken cancellationToken, bool allowRetarget = true)
        {
            double bestDistance = double.MaxValue;
            int sinceImproved = 0;
            int misses = 0;
            int retargets = 0;
            Rect area = ShiftArea;
            var inner = new Rect(area.X + 20, area.Y + 20, area.Width - 40, area.Height - 40);
            for (int iteration = 0; iteration < _options.MaxIterations; iteration++)
            {
                Point2d expected = target - _view;
                Point2d actual = expected;
                double fromCursor = MapVision.Distance(expected, Cursor);
                DetectedIcon? seen = Detect(current)
                    .Where(icon => MapVision.Distance(icon.Center, expected) <= SnapRadius)
                    .OrderBy(icon => MapVision.Distance(icon.Center, expected))
                    .Cast<DetectedIcon?>()
                    .FirstOrDefault();
                if (seen is null && (_overview is not null || _reference is not null) && RelocalizeNear(current))
                {
                    // 地図と重ねて View を直したので、アイコンの見える場所を見直す。
                    expected = target - _view;
                    actual = expected;
                    fromCursor = MapVision.Distance(expected, Cursor);
                    seen = Detect(current)
                        .Where(icon => MapVision.Distance(icon.Center, expected) <= SnapRadius)
                        .OrderBy(icon => MapVision.Distance(icon.Center, expected))
                        .Cast<DetectedIcon?>()
                        .FirstOrDefault();
                }

                if (seen is DetectedIcon icon)
                {
                    actual = icon.Center;
                    _view = target - actual;
                    misses = 0;
                }
                else if (inner.Contains((int)expected.X, (int)expected.Y) && fromCursor > SnapRadius)
                {
                    // 見えているはずの場所にアイコンが無い（地図のずれ、または消えたアイコン）。
                    if (++misses >= 3)
                    {
                        _log($"予定の場所 ({expected.X:F0}, {expected.Y:F0}) にアイコンが見つからないので、この候補は飛ばします。");
                        return false;
                    }
                }

                Point2d delta = actual - Cursor;
                double distance = Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
                if (distance <= _options.Tolerance && seen is null && !allowRetarget)
                {
                    // 見積もりの場所に着いた。アイコンがカーソルに隠れていることもあるので、札で確かめてもらう。
                    return true;
                }

                if (distance <= _options.Tolerance && seen is null && !IconUnderCursor(current))
                {
                    // 動いた量からの見積もりでは着いたが、カーソルの下にアイコンが無い（地図の位置がずれている）。
                    // 近くに見えるアイコンへ合わせ直す。
                    if (retargets < 2 && NearestIconAround(current) is Point2d nearby)
                    {
                        retargets++;
                        target = nearby + _view;
                        bestDistance = double.MaxValue;
                        sinceImproved = 0;
                        _log($"予定の場所にアイコンが無いので、近くのアイコン（画面の {nearby.X:F0}, {nearby.Y:F0}）に合わせ直します。");
                        continue;
                    }

                    _log("予定の場所にアイコンが見つからないので、この候補は飛ばします。");
                    return false;
                }

                if (distance <= _options.Tolerance)
                {
                    _log($"アイコンにカーソルが合いました（ずれ {distance:F0}px）。");
                    return true;
                }

                if (distance < bestDistance - 1)
                {
                    bestDistance = distance;
                    sinceImproved = 0;
                }
                else if (++sinceImproved >= 8)
                {
                    _log($"カーソルがアイコンに近づきません（残り {distance:F0}px）。この候補は飛ばします。");
                    return false;
                }

                bool full = distance > 80;
                double angleScale = 127 / distance * (full ? 1.0 : 0.5);
                byte x = (byte)Math.Clamp(Math.Round(128 + delta.X * angleScale), 0, 255);
                byte y = (byte)Math.Clamp(Math.Round(128 + delta.Y * angleScale), 0, 255);
                // 近いときは少し手前で止まるようにして、行き過ぎを防ぐ。
                double want = full ? distance : distance * 0.8;
                StickPulse(ref current, x, y, delta * (1 / distance), want, full, cancellationToken);
            }

            _log($"{_options.MaxIterations} 回動かしてもカーソルが合いませんでした。この候補は飛ばします。");
            return false;
        }

        /// <summary>カーソルの真下にアイコンが見えるか。</summary>
        private bool IconUnderCursor(Frame frame) =>
            MapVision.DetectIcons(frame.Bgr, _icons, ShiftArea, _options.IconMatchThreshold, _options.IconScales)
                .Any(icon => MapVision.Distance(icon.Center, Cursor) <= Math.Max(_options.Tolerance + 6, _options.CursorRingRadius * 0.8));

        /// <summary>カーソルの近く（40〜160px）に見えるアイコンのうち、一番近いもの。</summary>
        private Point2d? NearestIconAround(Frame frame) =>
            MapVision.DetectIcons(frame.Bgr, _icons, ShiftArea, _options.IconMatchThreshold, _options.IconScales)
                .Select(icon => icon.Center)
                .Where(center => MapVision.Distance(center, Cursor) is >= 40 and <= 160)
                .OrderBy(center => MapVision.Distance(center, Cursor))
                .Cast<Point2d?>()
                .FirstOrDefault();

        /// <summary>
        /// 今の View の周り（±160px）で、地図の縮小画像と今の画面を重ねて View を直す。
        /// 遠くへ動かす間に積み重なったずれや、地図の場所ごとのわずかなずれを直すため。直したら true。
        /// </summary>
        private bool RelocalizeNear(Frame current)
        {
            if (_reference is not null)
            {
                return RelocalizeOnReference(current, 30, out _);
            }

            (Point2d view, double score) = MapVision.Localize(
                _overview!, current.Gray, ShiftArea, CursorExclude, _overviewScale, _view, 160);
            if (score < _options.LocalizeThreshold + 0.15 || MapVision.Distance(view, _view) < _overviewScale)
            {
                return false;
            }

            _view = view;
            return true;
        }

        /// <summary>
        /// カーソルの周りと、登録した目的地の画像の一致度。地名の札が出るのを待つため、少し待って何枚か見る。
        /// 一致した場所がカーソルからずれていれば（よく似た別の場所）、一致とはみなさない。
        /// </summary>
        private double VerifyDestination(Mat template, ref Frame current, CancellationToken cancellationToken)
        {
            int size = Math.Max(template.Width, template.Height) + 48;
            var area = new Rect(_options.CursorX - size / 2, _options.CursorY - size / 2, size, size);
            double best = 0;
            for (int i = 0; i < 3; i++)
            {
                if (i == 0)
                {
                    ReplaceWithStill(ref current, cancellationToken);
                }
                else
                {
                    _io.Wait(150, cancellationToken);
                    current.Dispose();
                    current = Frame.Capture(_io, cancellationToken);
                }
                (Point2d center, double score) = NavigationImages.FindTemplate(current.Gray, template, _options.CursorHoleSize, _options.LabelMaskHeight, area);
                if (MapVision.Distance(center, Cursor) > _options.Tolerance + 12)
                {
                    score = Math.Min(score, _options.MatchThreshold - 0.01);
                }

                best = Math.Max(best, score);
                if (best >= _options.MatchThreshold)
                {
                    break;
                }
            }

            return best;
        }

        // ------------------------------------------------------------------
        // 地図画像（map_clickable.png）を使って目的地へカーソルを合わせる
        // ------------------------------------------------------------------

        /// <summary>
        /// 地図画像で選んだ目的地（destination.ReferenceX/Y）へカーソルを合わせる。マップは開いて縮尺をそろえた状態で呼ぶ。
        /// 1. 今のマップ画面（開いた直後はプレイヤーの現在地）を地図画像から探して、カーソルが地図画像のどこ（どのエリア）にあるか、
        ///    目的地がどの方角かを調べる。はっきりしなければ、画面に出ているエリア名の周りだけで探す。
        /// 2. 目的地のエリアへ向かって動かす。動かすたびに地図画像と重ねて位置を直し、エリアに入ったか確かめる。
        ///    数回ごとに画面のエリア名・町の名前を読み、文字の場所が今の位置と合っているか確かめる（合わなければ直す）。
        /// 3. 目的地の近くで 1 段拡大して（ReferenceFinalZoom）位置を合わせ直し、目的地のそらをとぶアイコンにカーソルを合わせる。
        /// template（登録した目的地の画像）があれば、合わせた後に照合する。戻り値は照合の一致度（template が無ければ 1）。
        /// </summary>
        public double AlignToReference(MapReference reference, MapDestination destination, Mat? template, CancellationToken cancellationToken)
        {
            RequireIcons();
            if (!destination.HasReferencePosition)
            {
                throw new NavigationException($"「{destination.Name}」には地図画像の位置がありません。地図画像から選んで登録してください。");
            }

            var targetOnReference = new Point2d(destination.ReferenceX!.Value, destination.ReferenceY!.Value);
            if (_learning is not null && _learning.TryGetPlace(destination.Name, out Point2d learnedPlace) &&
                MapVision.Distance(learnedPlace, targetOnReference) <= 80)
            {
                _log($"「{destination.Name}」は前に札の名前で確かめた位置 ({learnedPlace.X:F0}, {learnedPlace.Y:F0}) を使います。");
                targetOnReference = learnedPlace;
            }

            string? targetArea = destination.Area ?? reference.AreaAt(targetOnReference.X, targetOnReference.Y);
            Frame current = Frame.Capture(_io, cancellationToken);
            _atFinalZoom = false;
            WakeCursor(ref current, cancellationToken);
            CalibrateCursor(current);
            double configuredScale = _options.ReferenceScale > 0 ? _options.ReferenceScale : 4.4;
            LearnedMotion? learnedMotion = _learning?.FindMotion(configuredScale);
            try
            {
                _reference = reference;
                _referenceScale = learnedMotion?.Scale > 0 ? learnedMotion.Scale : configuredScale;
                if (learnedMotion is not null)
                {
                    if (learnedMotion.FullMsPerPixel > 0)
                    {
                        _fullMsPerPixel = learnedMotion.FullMsPerPixel;
                        _fullCalibrated = true;
                    }

                    if (learnedMotion.HalfMsPerPixel > 0)
                    {
                        _halfMsPerPixel = learnedMotion.HalfMsPerPixel;
                        _halfCalibrated = true;
                    }

                    _settleMilliseconds = learnedMotion.SettleMilliseconds;
                    _log($"前回までに覚えたことを使います: 倍率 {_referenceScale:F2}, スティックの速さ {_fullMsPerPixel:F2}ms/px, " +
                         $"画面が止まるまで 約 {_settleMilliseconds:F0}ms（{learnedMotion.Runs} 回分）。");
                }
                _confirmedLabels.Clear();
                MapReferenceMatch match = default;
                if (_options.ReferenceFindPlayer && FindPlayerOnOverview(ref current, cancellationToken) is Point2d player)
                {
                    // 全体図で見つけた現在地の周りだけで、今の画面を地図画像から探す（似た場所との取り違えが無い）。
                    match = reference.Locate(current.Bgr, _options, player, 60, baseScaleOverride: _referenceScale);
                    if (match.Score < _options.ReferenceLocateThreshold)
                    {
                        // 海の近くなど模様の少ない所。全体図のアイコンの位置をそのまま使う（地図画像で数 px のずれ）。
                        _log($"現在地の周りで地図画像と合いませんでした（一致度 {match.Score:F2}）。全体図で見つけた位置をそのまま使います。");
                        match = new MapReferenceMatch(player, _options.ReferenceLocateThreshold, _referenceScale, 0);
                    }
                }

                bool searchedWhole = false;
                if (match.Score <= 0)
                {
                    match = reference.Locate(current.Bgr, _options, baseScaleOverride: _referenceScale);
                    searchedWhole = true;
                }

                // 地図画像全体から探したときは、2 番目に良い場所との差も見る（似た場所との取り違えを避ける）。
                // はっきりしなければ、画面に見えるポケセン・羽根のアイコンの並びから探す。
                if ((match.Score < _options.ReferenceLocateThreshold || (searchedWhole && match.Margin < _options.ReferenceMarginThreshold)) &&
                    LocateByVisibleIcons(current, null, 0) is { } byIcons)
                {
                    _log($"画面のアイコンの並びから位置が分かりました（重なった割合 {byIcons.Score:F2}）。");
                    match = byIcons;
                    searchedWhole = false;
                }

                if (match.Score < _options.ReferenceLocateThreshold || (searchedWhole && match.Margin < _options.ReferenceMarginThreshold))
                {
                    // 地図画像全体からでは分からない（似た場所が多い）ときは、画面に出ているエリア名の周りだけで探す。
                    _log($"今のマップ画面が地図画像のどこかはっきりしません（一致度 {match.Score:F2}, 2 番目との差 {match.Margin:F2}）。画面の地名から探します。");
                    match = LocateByLabels(current, null) ?? throw new NavigationException(
                        $"今のマップ画面が地図画像のどこか分かりません（一致度 {match.Score:F2}, 2 番目との差 {match.Margin:F2}）。" +
                        "海の上など模様の少ない所なら、陸の上にカーソルを動かしてからやり直してください。" +
                        $"縮尺そろえと ReferenceScale（今は {_options.ReferenceScale:F2}）が合っているか確かめてください。");
                }

                _referenceScale = match.Scale;
                double travelScale = match.Score >= 0.75 && (!searchedWhole || match.Margin >= _options.ReferenceMarginThreshold * 2) ? match.Scale : 0;
                _view = match.Cursor * match.Scale - Cursor;
                string? here = reference.AreaAt(match.Cursor.X, match.Cursor.Y);
                Point2d toTarget = targetOnReference - match.Cursor;
                _log($"今のカーソル（プレイヤーの現在地）は地図画像の ({match.Cursor.X:F0}, {match.Cursor.Y:F0})・{here ?? "エリア不明"} です" +
                     $"（一致度 {match.Score:F2}, 2 番目との差 {match.Margin:F2}, 倍率 {match.Scale:F2}）。" +
                     $"目的地「{destination.Name}」は ({targetOnReference.X:F0}, {targetOnReference.Y:F0})・{targetArea ?? "エリア不明"}、" +
                     $"{DescribeDirection(toTarget)}へ {toTarget.X * match.Scale:F0}, {toTarget.Y * match.Scale:F0}px（画面）です。");
                if (_labels is null && _options.ReferenceLabelCheckInterval > 0)
                {
                    _log("画面の文字を読めないので、地名では確かめずに進みます（日本語の文字認識が入っているか確かめてください）。");
                }

                CheckLabels(current, "スタート");
                if (targetArea is not null && here == targetArea)
                {
                    _log($"もう {targetArea} の中にいます。目的地の近くへ動かします。");
                }
                else if (targetArea is not null)
                {
                    _log($"{targetArea} へ向かいます。");
                }

                Point2d target = targetOnReference * _referenceScale;
                TravelNear(target, targetArea, here, ref current, cancellationToken);

                if (_options.ReferenceFinalZoom.Count > 0 && _options.ReferenceFinalScale > _referenceScale * 1.3)
                {
                    ZoomForFinish(ref current, cancellationToken);
                    target = targetOnReference * _referenceScale;
                    TravelNear(target, targetArea, targetArea, ref current, cancellationToken);
                }

                RememberMotion(configuredScale, travelScale);
                _log("目的地が画面に入りました。そらをとぶアイコンにカーソルを合わせます。");
                bool? named = ConfirmByName(destination.Name, targetOnReference, ref current, cancellationToken);
                if (named == false)
                {
                    throw new NavigationException(
                        $"目的地の周りのアイコンの札を順に読みましたが、「{destination.Name}」がありませんでした。" +
                        "目的地の名前がゲームの札の文字と同じか、地図画像で選んだ場所が合っているか確かめてください。");
                }

                if (named == true)
                {
                    if (template is not null && !template.Empty())
                    {
                        _log("札の名前で確かめたので、登録した画像との照合はしません。");
                    }

                    return 1.0;
                }

                bool aligned = MoveCursorTo(target, ref current, cancellationToken);
                aligned = SnapToNearbyIcon(ref current, target - _view, cancellationToken) || aligned;
                if (!aligned)
                {
                    throw new NavigationException(
                        $"「{destination.Name}」の場所にそらをとぶアイコンが見つからず、カーソルを合わせられませんでした。" +
                        "地図画像で選んだ場所がアイコンの上か、ReferenceScale が合っているか確かめてください。");
                }

                if (template is null || template.Empty())
                {
                    _log($"「{destination.Name}」にカーソルを合わせました。");
                    return 1.0;
                }

                double score = VerifyDestination(template, ref current, cancellationToken);
                if (score < _options.MatchThreshold)
                {
                    throw new NavigationException(
                        $"カーソルを合わせた場所が、登録した「{destination.Name}」の画像と一致しません（一致度 {score:F2} < {_options.MatchThreshold:F2}）。");
                }

                _log($"「{destination.Name}」と一致しました（一致度 {score:F2}）。");
                return score;
            }
            finally
            {
                current.Dispose();
                _reference = null;
                _learning?.Save();
            }
        }

        /// <summary>倍率を覚える。設定値から 8% より離れた値にはしない。</summary>
        private static double LearnScale(double previous, double observed, double configured) =>
            Math.Clamp(MapLearning.Blend(previous, observed, 0.2), configured * 0.92, configured * 1.08);

        /// <summary>この縮尺で分かった倍率・スティックの速さ・画面が止まるまでの時間を覚える。</summary>
        private void RememberMotion(double configuredScale, double travelScale)
        {
            if (_learning is null)
            {
                return;
            }

            LearnedMotion motion = _learning.GetMotion(configuredScale);
            if (travelScale > 0)
            {
                motion.Scale = LearnScale(motion.Scale, travelScale, configuredScale);
            }
            if (_fullCalibrated)
            {
                motion.FullMsPerPixel = MapLearning.Blend(motion.FullMsPerPixel, _fullMsPerPixel);
            }

            if (_halfCalibrated)
            {
                motion.HalfMsPerPixel = MapLearning.Blend(motion.HalfMsPerPixel, _halfMsPerPixel);
            }

            if (_settleSamples > 0)
            {
                motion.SettleMilliseconds = MapLearning.Blend(motion.SettleMilliseconds, _settleMilliseconds);
            }

            motion.Runs++;
        }

        /// <summary>
        /// 目的地の周りに見えるアイコンへ、目的地に近い順にカーソルを合わせ、上に出る札（名前の吹き出し）を読んで、
        /// 目的地の名前と同じアイコンを探す。読んだ名前と位置は覚えておき、次から使う。
        /// 戻り値: true = 名前が一致するアイコンに合わせた、false = どれも違った、null = 札を読めない（文字認識が無いなど）。
        /// </summary>
        private bool? ConfirmByName(string destinationName, Point2d targetOnReference, ref Frame current, CancellationToken cancellationToken)
        {
            if (_labels is null || _reference is null || _options.NameCheckCandidates <= 0)
            {
                return null;
            }

            ReplaceWithStill(ref current, cancellationToken);
            Point2d target = targetOnReference * _referenceScale;
            Rect area = ShiftArea;
            double reach = Math.Min(area.Width, area.Height) * 0.5;
            // カーソルの近くのアイコンも候補にする（いつもの Detect はカーソルの絵との取り違えを避けて外している）。
            List<Point2d> candidates = MapVision.DetectIcons(current.Bgr, _icons, ShiftArea, _options.IconMatchThreshold, _options.IconScales)
                .Select(icon => icon.Center + _view)
                .Where(onMap => MapVision.Distance(onMap, target) <= reach)
                .OrderBy(onMap => MapVision.Distance(onMap, target))
                .Take(_options.NameCheckCandidates)
                .ToList();
            if (!candidates.Any(onMap => MapVision.Distance(onMap, target) <= SnapRadius))
            {
                // 目的地の場所のアイコンが見えない（カーソルに隠れているなど）ときは、目的地の場所から確かめる。
                candidates.Insert(0, target);
            }

            // 地図画像のアイコンの位置も候補にする（画面で見つけにくいアイコンもある）。
            foreach ((Point2d center, string _) in _reference.Icons)
            {
                Point2d onMap = center * _referenceScale;
                if (MapVision.Distance(onMap, target) <= reach && !candidates.Any(known => MapVision.Distance(known, onMap) <= SnapRadius))
                {
                    candidates.Add(onMap);
                }
            }

            candidates = candidates.OrderBy(onMap => MapVision.Distance(onMap, target)).Take(_options.NameCheckCandidates).ToList();
            _log($"目的地の周りのアイコン {candidates.Count} 個に近い順でカーソルを合わせ、札の名前を確かめます。");

            int tried = 0;
            int unread = 0;
            var seen = new List<Point2d>();
            // 今カーソルがアイコンの上にあれば（アイコンがカーソルに隠れていても）札が出ているので、まずそれを読む。
            candidates.Insert(0, Cursor + _view);
            for (int index = 0; index < candidates.Count; index++)
            {
                Point2d candidate = candidates[index];
                if (seen.Any(done => MapVision.Distance(done, candidate) <= SnapRadius))
                {
                    continue;
                }

                if (index > 0 && !MoveCursorTo(candidate, ref current, cancellationToken, allowRetarget: false))
                {
                    continue;
                }

                // カーソルの周りにそらをとぶアイコンが見えれば、ぴったり合わせてから札を読む。
                SnapToNearbyIcon(ref current, index > 0 ? candidate - _view : null, cancellationToken);

                Point2d onMap = Cursor + _view;
                Point2d onReference = onMap * (1 / _referenceScale);
                string? name = ReadPopup(ref current, cancellationToken);
                // 札が出た場所は済み。出なかったときは、その候補だけ済みにする（すぐ近くの別のアイコンは確かめる）。
                seen.Add(candidate);
                if (name is not null)
                {
                    seen.Add(onMap);
                }

                // カーソルが動いたので、さっきまでカーソルに隠れていたアイコンが見えることがある。候補に足す。
                foreach (DetectedIcon icon in MapVision.DetectIcons(current.Bgr, _icons, ShiftArea, _options.IconMatchThreshold, _options.IconScales))
                {
                    Point2d found = icon.Center + _view;
                    if (MapVision.Distance(found, target) <= reach &&
                        !candidates.Any(known => MapVision.Distance(known, found) <= SnapRadius) &&
                        !seen.Any(done => MapVision.Distance(done, found) <= SnapRadius) &&
                        candidates.Count < _options.NameCheckCandidates + 4)
                    {
                        // 目的地に近い順を保つ。
                        int insertAt = candidates.FindIndex(index + 1, known => MapVision.Distance(known, target) > MapVision.Distance(found, target));
                        candidates.Insert(insertAt < 0 ? candidates.Count : insertAt, found);
                    }
                }

                if (name is null)
                {
                    if (index > 0)
                    {
                        tried++;
                        unread++;
                        _log("札が出ていないか、文字を読めませんでした。");
                    }

                    continue;
                }

                tried++;

                _learning?.RememberPlace(name, onReference);
                if (MapReference.NamesMatch(name, destinationName))
                {
                    _log($"札は「{name}」です。目的地「{destinationName}」に合いました（地図画像の {onReference.X:F0}, {onReference.Y:F0}）。");
                    _learning?.RememberPlace(destinationName, onReference);
                    return true;
                }

                _log($"札は「{name}」でした。次のアイコンを確かめます。");
            }

            if (tried == 0 || unread == tried)
            {
                _log("札の名前を確かめられなかったので、地図画像の位置で合わせます。");
                return null;
            }

            return false;
        }

        /// <summary>カーソルの上に出る札を読む。少し待ってから読み、読めなければ null。</summary>
        private string? ReadPopup(ref Frame current, CancellationToken cancellationToken, bool quick = false, int? tries = null)
        {
            _lastPopupKnown = false;
            string? result = ReadPopupCore(ref current, cancellationToken, quick, tries);
            if (result is not null)
            {
                LastReadLabel = result;
            }

            return result;
        }

        /// <summary>最後に読めた札（画面に今の様子を出すため）。</summary>
        public string? LastReadLabel { get; private set; }

        private string? ReadPopupCore(ref Frame current, CancellationToken cancellationToken, bool quick, int? tries)
        {
            var popup = new Rect(_options.CursorX + _options.PopupOffsetX, _options.CursorY + _options.PopupOffsetY, _options.PopupWidth, _options.PopupHeight)
                .Intersect(new Rect(0, 0, NavigationImages.BaseWidth, NavigationImages.BaseHeight));
            var expectedCenter = new Point2d(_options.CursorX, _options.CursorY + _options.PopupOffsetY + _options.PopupHeight / 2.0);
            // 札はカーソルが止まってから少し遅れて出るので、出るまで何回か読み直す。
            int attempts = tries ?? (quick ? 1 : 3);
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                _io.Wait(attempt == 0 ? _options.PopupWaitMilliseconds : 300, cancellationToken);
                current.Dispose();
                current = Frame.Capture(_io, cancellationToken);
                // 札の吹き出しがあるときだけ、その中の文字を読む（地図の白い地名を札と取り違えない）。
                Rect readArea = popup;
                if (_options.RequirePopupBox)
                {
                    var search = new Rect(popup.X - 40, popup.Y - 40, popup.Width + 80, popup.Height + 80);
                    if (MapVision.FindPopupBox(current.Bgr, search) is not Rect box)
                    {
                        continue;
                    }

                    readArea = new Rect(box.X - 4, box.Y - 4, box.Width + 8, box.Height + 8);
                }

                IReadOnlyList<MapLabel> labels;
                try
                {
                    labels = _labels!.Read(current.Bgr, readArea);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _log($"札を読めませんでした: {exception.Message}");
                    return null;
                }

                List<MapLabel> ordered = labels
                    .Where(label => MapReference.NormalizeLabel(label.Text).Length >= 2)
                    .OrderBy(label => MapVision.Distance(label.Center, expectedCenter))
                    .ToList();
                // 知っている名前（地図に登録した名前・地点一覧の名前）に近ければ、その名前に読み直す（文字認識の読み違いを直す）。
                List<string> known = KnownNames();
                foreach (MapLabel label in ordered)
                {
                    if (MapNames.Best(label.Text, known) is string corrected)
                    {
                        if (MapReference.NormalizeLabel(corrected) != MapReference.NormalizeLabel(label.Text))
                        {
                            _log($"札「{label.Text.Trim()}」を「{corrected}」と読みました。");
                        }

                        _lastPopupKnown = true;
                        return corrected;
                    }
                }

                if (ordered.Count > 0 && attempt == attempts - 1)
                {
                    _lastPopupKnown = false;
                    return ordered[0].Text.Trim();
                }
            }

            return null;
        }

        /// <summary>
        /// 目的地（地図座標）が画面の内側に入るまで、スティックを全部倒して動かす。
        /// 動かすたびに地図画像と重ねて位置を直し、エリアが変わったらログに出す。
        /// </summary>
        private void TravelNear(Point2d target, string? targetArea, string? startArea, ref Frame current, CancellationToken cancellationToken)
        {
            Rect area = ShiftArea;
            // 目的地がこの範囲（カーソルからの距離）に入れば、あとはアイコンを見ながら合わせる。
            double arrive = Math.Min(area.Width, area.Height) * 0.35;
            // 途中の曲がり角（ルートの点）はこの距離まで近づけば次へ進む。
            const double waypointArrive = 40;
            Point2d targetOnReference = target * (1 / _referenceScale);
            string? lastArea = startArea;
            int lost = 0;
            int recoveries = 0;
            Point2d? lastGood = CursorOnReference is var start && !_reference!.IsWater(start.X, start.Y) ? start : null;
            List<Point2d> route = PlanRoute(targetOnReference);
            double bestDistance = double.MaxValue;
            int sinceImproved = 0;
            for (int pulse = 0; pulse < _options.ReferenceTravelMaxPulses; pulse++)
            {
                while (route.Count > 1 && MapVision.Distance(route[0] * _referenceScale, Cursor + _view) <= waypointArrive)
                {
                    route.RemoveAt(0);
                    bestDistance = double.MaxValue;
                    sinceImproved = 0;
                }

                bool final = route.Count == 1;
                Point2d goal = final ? target : route[0] * _referenceScale;
                Point2d delta = goal - (Cursor + _view);
                double distance = Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
                if (final && distance <= arrive)
                {
                    return;
                }

                if (distance < bestDistance - 5)
                {
                    bestDistance = distance;
                    sinceImproved = 0;
                }
                else if (++sinceImproved >= 6)
                {
                    // 近づかない: 海の上・位置の見積もりのずれなど。位置を確かめ直してルートを作り直す（3 回まで）。
                    if (recoveries < 3)
                    {
                        route = RecoverToLand(lastGood, targetOnReference, route, ref recoveries, ref current, cancellationToken);
                        lost = 0;
                        bestDistance = double.MaxValue;
                        sinceImproved = 0;
                        continue;
                    }

                    throw new NavigationException($"目的地に近づきません（残り {distance:F0}px）。マップの端に引っかかっていないか確かめてください。");
                }

                Point2d direction = delta * (1 / Math.Max(distance, 1));
                byte x = (byte)Math.Clamp(Math.Round(128 + direction.X * 127), 0, 255);
                byte y = (byte)Math.Clamp(Math.Round(128 + direction.Y * 127), 0, 255);
                StickPulse(ref current, x, y, direction, final ? distance - arrive * 0.5 : distance, true, cancellationToken);

                bool areaChanged = false;
                if (RelocalizeOnReference(current, 40, out MapReferenceMatch match))
                {
                    lost = 0;
                    if (!_reference!.IsWater(match.Cursor.X, match.Cursor.Y))
                    {
                        lastGood = match.Cursor;
                    }

                    string? now = _reference.AreaAt(match.Cursor.X, match.Cursor.Y);
                    if (now is not null && now != lastArea)
                    {
                        _log(now == targetArea
                            ? $"{now} に入りました（地図画像の {match.Cursor.X:F0}, {match.Cursor.Y:F0}）。"
                            : $"{now} を通っています（地図画像の {match.Cursor.X:F0}, {match.Cursor.Y:F0}）。");
                        lastArea = now;
                        areaChanged = true;
                    }
                }
                else
                {
                    lost++;
                    // 海の上で位置が分からなくなったら、最後に位置が分かった陸へ戻ってルートを作り直す。
                    Point2d estimate = CursorOnReference;
                    if (lost >= 3 || (lost >= 2 && _reference!.IsWater(estimate.X, estimate.Y)))
                    {
                        route = RecoverToLand(lastGood, targetOnReference, route, ref recoveries, ref current, cancellationToken);
                        lost = 0;
                        bestDistance = double.MaxValue;
                        sinceImproved = 0;
                        continue;
                    }
                }

                int interval = _options.ReferenceLabelCheckInterval;
                if (interval > 0 && (areaChanged || (pulse + 1) % interval == 0))
                {
                    CheckLabels(current, lastArea);
                }
            }

            throw new NavigationException($"スティックを {_options.ReferenceTravelMaxPulses} 回倒しても目的地の近くに着きませんでした。");
        }

        /// <summary>
        /// カーソルの近くのそらをとぶアイコンに合わせて札を読み、lookup（名前 → 地図座標）で分かる名前なら、
        /// カーソルがそのアイコンの上にあるとして位置（View）を直す。直せたら true。
        /// </summary>
        private bool RelocalizeByNearbyName(ref Frame current, Func<string, Point2d?> lookup, CancellationToken cancellationToken)
        {
            if (_labels is null)
            {
                return false;
            }

            ReplaceWithStill(ref current, cancellationToken);
            string? name = ReadPopup(ref current, cancellationToken);
            if (name is null && SnapToNearbyIcon(ref current, null, cancellationToken))
            {
                name = ReadPopup(ref current, cancellationToken);
            }

            if (name is null)
            {
                _log("カーソルの近くにそらをとぶアイコンが無く、札で位置を確かめられませんでした。");
                return false;
            }

            if (lookup(name) is not Point2d known)
            {
                _log($"札は「{name}」でしたが、地図データにない名前なので位置は直せませんでした。");
                return false;
            }

            _view = known - Cursor;
            _log($"札は「{name}」でした。地図データのこの地点の座標 ({known.X:F0}, {known.Y:F0}) で位置を直しました。");
            return true;
        }

        /// <summary>今のカーソルの地図画像での位置（見積もり）。</summary>
        private Point2d CursorOnReference => (Cursor + _view) * (1 / _referenceScale);

        /// <summary>今の位置から目的地までの、なるべく陸を通るルートを作り、通るエリアと最初の方角をログに出す。</summary>
        private List<Point2d> PlanRoute(Point2d targetOnReference)
        {
            // 地図の外（海の外側）にいるときは、地図の端からのルートにする。
            Point2d from = new(
                Math.Clamp(CursorOnReference.X, 0, _reference!.Width - 1),
                Math.Clamp(CursorOnReference.Y, 0, _reference.Height - 1));
            List<Point2d> route = _reference.PlanRoute(from, targetOnReference);
            List<string> areas = _reference.AreasAlong(from, route);
            _log($"ルート: {string.Join(" → ", areas)}（曲がり角 {route.Count - 1} か所）。最初は{DescribeDirection(route[0] - from)}へ進みます。");
            return route;
        }

        /// <summary>
        /// 海の上などで位置が分からなくなったとき、最後に位置が分かった陸（無ければ一番近い陸）へ戻り、
        /// 位置を確かめ直してから、目的地までのルートを作り直す。3 回戻っても駄目なら NavigationException。
        /// </summary>
        private List<Point2d> RecoverToLand(
            Point2d? lastGood, Point2d targetOnReference, List<Point2d> route, ref int recoveries, ref Frame current, CancellationToken cancellationToken)
        {
            if (++recoveries > 3)
            {
                throw new NavigationException("位置が分からなくなり、3 回確かめ直しても目的地へ近づけませんでした（海の上・マップの端など）。");
            }

            Point2d estimate = CursorOnReference;
            // カーソルの近くのアイコンに合わせて札を読み、前に名前を確かめた地点なら、その位置で戻す。
            if (_learning is not null &&
                RelocalizeByNearbyName(ref current, name => _learning.TryGetPlace(name, out Point2d place) ? place * _referenceScale : null, cancellationToken))
            {
                return PlanRoute(targetOnReference);
            }

            Point2d land;
            if (!_reference!.IsWater(estimate.X, estimate.Y))
            {
                // 見積もりでは陸の上: その場で位置を確かめ直す。
                land = estimate;
                _log($"位置が怪しくなりました（見積もり 地図画像の {estimate.X:F0}, {estimate.Y:F0}）。その場で位置を確かめ直します。");
            }
            else
            {
                // ルートの先（目的地側）に近い陸があれば、戻らずにそこへ渡る（湖や入り江を越えるルートのとき）。
                land = LandAhead(estimate, route) ?? lastGood ?? _reference.NearestLand(estimate);
                _log($"海の上で位置が分からなくなりました（見積もり 地図画像の {estimate.X:F0}, {estimate.Y:F0}）。" +
                     $"陸の ({land.X:F0}, {land.Y:F0}) へ戻ります。");
            }

            bool found = false;
            for (int i = 0; i < 10 && !found; i++)
            {
                Point2d delta = land * _referenceScale - (Cursor + _view);
                double distance = Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
                if (distance > 20)
                {
                    Point2d direction = delta * (1 / distance);
                    byte x = (byte)Math.Clamp(Math.Round(128 + direction.X * 127), 0, 255);
                    byte y = (byte)Math.Clamp(Math.Round(128 + direction.Y * 127), 0, 255);
                    StickPulse(ref current, x, y, direction, distance, true, cancellationToken);
                }

                found = RelocalizeOnReference(current, 80, out _);
                if (distance <= 20 && !found)
                {
                    break;
                }
            }

            if (!found)
            {
                // 近くで合わなければ、地図画像全体（画像の模様、アイコンの並び）から探す。
                MapReferenceMatch whole = _reference!.Locate(current.Bgr, _options, fixedScale: _referenceScale);
                if (whole.Score >= _options.ReferenceLocateThreshold && whole.Margin >= _options.ReferenceMarginThreshold)
                {
                    _view = whole.Cursor * _referenceScale - Cursor;
                    found = true;
                }
                else if (LocateByVisibleIcons(current, null, 0) is { } byIcons)
                {
                    _view = byIcons.Cursor * _referenceScale - Cursor;
                    found = true;
                }
            }

            Point2d now = CursorOnReference;
            _log(found
                ? $"位置を確かめました: 地図画像の ({now.X:F0}, {now.Y:F0})・{_reference!.AreaAt(now.X, now.Y) ?? "エリア不明"}。ルートを作り直します。"
                : "位置を確かめられませんでしたが、見積もりの位置からルートを作り直します。");
            return PlanRoute(targetOnReference);
        }

        /// <summary>今の見積もりからルートをたどって、最初に陸になる点（150px 以内）。無ければ null。</summary>
        private Point2d? LandAhead(Point2d from, List<Point2d> route)
        {
            Point2d previous = from;
            double travelled = 0;
            foreach (Point2d next in route)
            {
                double length = MapVision.Distance(previous, next);
                for (double t = 4; t <= length; t += 4)
                {
                    Point2d p = previous + (next - previous) * (t / length);
                    if (travelled + t > 150)
                    {
                        return null;
                    }

                    if (!_reference!.IsWater(p.X, p.Y))
                    {
                        // 岸ぎわは模様が少ないので、少し内側まで入る。
                        Point2d inland = previous + (next - previous) * (Math.Min(length, t + 16) / length);
                        return _reference.IsWater(inland.X, inland.Y) ? p : inland;
                    }
                }

                travelled += length;
                previous = next;
            }

            return null;
        }

        /// <summary>画面に見えるそらをとぶアイコンの並びから、地図画像での位置を探す（near を渡すとその周り radius だけ）。</summary>
        private MapReferenceMatch? LocateByVisibleIcons(Frame current, Point2d? near, double radius)
        {
            List<DetectedIcon> visible = MapVision.DetectIcons(current.Bgr, _icons, ShiftArea, _options.IconMatchThreshold, _options.IconScales);
            return _reference!.LocateByIcons(
                visible, Cursor, _referenceScale, near is null ? _options.ReferenceScaleTolerance : 0.02, near, radius, 3);
        }

        /// <summary>
        /// マップを開いた直後（縮尺をそろえた状態）に呼ぶ。全体図でプレイヤーのアイコンを探して、地図画像での現在地を返す。
        /// 見つからなければ null。
        /// </summary>
        public Point2d? LocatePlayer(MapReference reference, CancellationToken cancellationToken)
        {
            _reference = reference;
            _atFinalZoom = false;
            Frame current = Frame.Capture(_io, cancellationToken);
            try
            {
                if (FindPlayerOnOverview(ref current, cancellationToken) is Point2d player)
                {
                    return player;
                }

                // 全体図でプレイヤーのアイコンが見つからない（町の中など、アイコンが建物に重なる）ときは、
                // 開いた直後のマップ画面（カーソルがプレイヤーの現在地にある）を地図画像と重ねて現在地を調べる。
                double scale = _options.ReferenceScale > 0 ? _options.ReferenceScale : 4.4;
                if (_learning?.FindMotion(scale) is { Scale: > 0 } learned)
                {
                    scale = learned.Scale;
                }

                _referenceScale = scale;
                MapReferenceMatch match = reference.Locate(current.Bgr, _options, baseScaleOverride: scale);
                if (match.Score >= _options.ReferenceLocateThreshold && match.Margin >= _options.ReferenceMarginThreshold)
                {
                    _log($"マップ画面を地図画像と重ねて現在地が分かりました: 地図画像の ({match.Cursor.X:F0}, {match.Cursor.Y:F0})・" +
                         $"{reference.AreaAt(match.Cursor.X, match.Cursor.Y) ?? "エリア不明"}（一致度 {match.Score:F2}, 2 番目との差 {match.Margin:F2}）。");
                    return match.Cursor;
                }

                if (LocateByVisibleIcons(current, null, 0) is { } byIcons)
                {
                    _log($"画面のアイコンの並びから現在地が分かりました: 地図画像の ({byIcons.Cursor.X:F0}, {byIcons.Cursor.Y:F0})。");
                    return byIcons.Cursor;
                }

                _log($"マップ画面からも現在地が分かりませんでした（一致度 {match.Score:F2}, 2 番目との差 {match.Margin:F2}）。");
                return null;
            }
            finally
            {
                current.Dispose();
            }
        }

        /// <summary>
        /// マップを一番縮小して（全体図）プレイヤーのアイコンを探し、地図画像での現在地を返す。終わったら元の縮尺に戻す。
        /// 見つからなければ null（元の縮尺には戻す）。
        /// </summary>
        private Point2d? FindPlayerOnOverview(ref Frame current, CancellationToken cancellationToken)
        {
            if (_reference?.PlayerIcon is null)
            {
                _log("プレイヤーのアイコン（MapIcons/player.png）が無いので、全体図での現在地探しは飛ばします。");
                return null;
            }

            foreach (TimedButton button in _options.ReferenceOverviewZoom)
            {
                _io.Press(button.Button, button.PressMilliseconds, button.WaitAfterMilliseconds, cancellationToken);
            }

            Point2d? found = null;
            try
            {
                using Frame overview = Frame.Capture(_io, cancellationToken);
                var mapArea = new Rect(_options.SearchX, _options.SearchY, _options.SearchWidth, _options.SearchHeight);
                (Point2d offset, double scale, double score) = _reference.LocateOverview(overview.Bgr, mapArea);
                // 左の縦のボタン列にもプレイヤーの顔があるので、島が映っている所だけで探す。
                var island = new Rect((int)offset.X - 10, (int)offset.Y - 10,
                    (int)(_reference.Width * scale) + 20, (int)(_reference.Height * scale) + 20).Intersect(mapArea);
                var player = scale > 0 ? _reference.FindPlayer(overview.Bgr, island) : null;
                if (score < 0.4 || player is null || player.Value.Score < _options.PlayerMatchThreshold)
                {
                    _log($"全体図でプレイヤーのアイコンが見つかりませんでした（島の一致度 {score:F2}, アイコンの一致度 {player?.Score ?? 0:F2}）。");
                }
                else
                {
                    found = (player.Value.Center - offset) * (1 / scale);
                    _log($"全体図でプレイヤーの現在地を見つけました: 地図画像の ({found.Value.X:F0}, {found.Value.Y:F0})・" +
                         $"{_reference.AreaAt(found.Value.X, found.Value.Y) ?? "エリア不明"}（アイコンの一致度 {player.Value.Score:F2}）。");
                }
            }
            finally
            {
                // 縮尺そろえ（例: ZL*4, ZR）の最後の ZR と同じ回数だけ拡大すれば、元の縮尺に戻る。
                List<TimedButton> zoomBack = _options.EffectiveZoomSequence
                    .AsEnumerable().Reverse().TakeWhile(button => button.Button == AutoGameApprication.Controller.SwitchButton.ZR).ToList();
                foreach (TimedButton button in zoomBack.Count > 0 ? zoomBack : _options.ReferenceOverviewReturn)
                {
                    _io.Press(button.Button, button.PressMilliseconds, button.WaitAfterMilliseconds, cancellationToken);
                }

                if (_atFinalZoom)
                {
                    // 仕上げの縮尺から全体図にしたときは、仕上げの縮尺まで戻す。
                    foreach (TimedButton button in _options.ReferenceFinalZoom)
                    {
                        _io.Press(button.Button, button.PressMilliseconds, button.WaitAfterMilliseconds, cancellationToken);
                    }
                }

                ReplaceWithStill(ref current, cancellationToken);
            }

            return found;
        }

        /// <summary>
        /// 目的地の近くで 1 段拡大して（ReferenceFinalZoom）、拡大後の倍率で地図画像と合わせ直す。
        /// 拡大はカーソルを中心に行われる想定だが、ずれても周りを探して合わせる。
        /// </summary>
        private void ZoomForFinish(ref Frame current, CancellationToken cancellationToken)
        {
            _atFinalZoom = true;
            Point2d cursorOnReference = (Cursor + _view) * (1 / _referenceScale);
            _log($"目的地の近くに着いたので、1 段拡大して位置を合わせ直します（{MapNavigationOptions.FormatButtonSequence(_options.ReferenceFinalZoom)}）。");
            foreach (TimedButton button in _options.ReferenceFinalZoom)
            {
                _io.Press(button.Button, button.PressMilliseconds, button.WaitAfterMilliseconds, cancellationToken);
            }

            ReplaceWithStill(ref current, cancellationToken);
            double finalScale = _learning?.FindMotion(_options.ReferenceFinalScale)?.Scale is > 0 and var learnedFinal
                ? learnedFinal
                : _options.ReferenceFinalScale;
            MapReferenceMatch match = _reference!.Locate(
                current.Bgr, _options, cursorOnReference, 60, baseScaleOverride: finalScale);
            if (match.Score < _options.ReferenceLocateThreshold)
            {
                // 模様で合わなければ、もう少し広く探し、それでも駄目ならアイコンの並びで探す。
                MapReferenceMatch wider = _reference.Locate(current.Bgr, _options, cursorOnReference, 120, baseScaleOverride: finalScale);
                if (wider.Score >= _options.ReferenceLocateThreshold)
                {
                    match = wider;
                }
                else
                {
                    _referenceScale = finalScale;
                    if (LocateByVisibleIcons(current, cursorOnReference, 120) is { } byIcons)
                    {
                        _log($"拡大後は画面のアイコンの並びで位置が分かりました（重なった割合 {byIcons.Score:F2}）。");
                        match = byIcons with { Score = Math.Max(byIcons.Score, _options.ReferenceLocateThreshold) };
                    }
                }
            }

            if (match.Score < _options.ReferenceLocateThreshold)
            {
                throw new NavigationException(
                    $"拡大した後のマップ画面が地図画像のどこか分かりません（一致度 {match.Score:F2}）。ReferenceFinalScale（今は {_options.ReferenceFinalScale:F2}）を確かめてください。");
            }

            _referenceScale = match.Scale;
            if (_learning is not null && match.Score >= 0.8)
            {
                // はっきり合ったときだけ倍率を覚える（あいまいな結果で覚えた倍率がずれていかないように）。
                LearnedMotion final = _learning.GetMotion(_options.ReferenceFinalScale);
                final.Scale = LearnScale(final.Scale, match.Scale, _options.ReferenceFinalScale);
            }

            _view = match.Cursor * match.Scale - Cursor;
            _log($"拡大しました。カーソルは地図画像の ({match.Cursor.X:F0}, {match.Cursor.Y:F0}) です（一致度 {match.Score:F2}, 倍率 {match.Scale:F2}）。");
        }

        /// <summary>
        /// 画面に出ているエリア名・町の名前を読み、今の位置（View）と合っているか確かめる。
        /// 文字の場所から計算した地図画像の位置が、そのエリアから離れていれば、そのエリアの周りで地図画像と合わせ直す。
        /// </summary>
        private void CheckLabels(Frame current, string? currentArea)
        {
            if (_labels is null || _reference is null)
            {
                return;
            }

            IReadOnlyList<MapLabel> read;
            try
            {
                read = _labels.Read(current.Bgr, ShiftArea);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _log($"画面の文字を読めませんでした: {exception.Message}");
                return;
            }

            Point2d cursorOnReference = (Cursor + _view) * (1 / _referenceScale);
            foreach (MapLabel label in read)
            {
                string? area = _reference.MatchLabel(label.Text);
                if (area is null)
                {
                    continue;
                }

                Point2d labelOnReference = cursorOnReference + (label.Center - Cursor) * (1 / _referenceScale);
                // 文字はエリアの中か、境界の近くに出る。地図画像で 25px（2 番目の縮尺で画面の約 55px）までは境界の外でもよい。
                if (_reference.IsNearArea(labelOnReference.X, labelOnReference.Y, area, 25))
                {
                    if (_confirmedLabels.Add(area))
                    {
                        _log($"画面に「{MapReference.NormalizeLabel(label.Text)}」（{area}）の文字があり、今の位置と合っています。");
                    }

                    continue;
                }

                Point2d estimate = CursorOnReference;
                if (RelocalizeOnReference(current, 40, out _))
                {
                    // 模様（またはアイコンの並び）では今の見積もりの近くで合うので、文字の場所の見積もりのほうを疑う。
                    continue;
                }

                _log($"画面の「{MapReference.NormalizeLabel(label.Text)}」（{area}）の文字の場所が、今の位置から見積もった場所と合いません。" +
                     $"{area} の周りで地図画像と合わせ直します。");
                MapReferenceMatch? relabeled = LocateByLabels(current, area);
                if (relabeled is { } far && MapVision.Distance(far.Cursor, estimate) > 150)
                {
                    _log($"合わせ直した場所 ({far.Cursor.X:F0}, {far.Cursor.Y:F0}) が今の見積もりから離れすぎているので使いません。");
                    relabeled = null;
                }

                if (relabeled is { } fixedMatch)
                {
                    _view = fixedMatch.Cursor * _referenceScale - Cursor;
                    _log($"位置を直しました: 地図画像の ({fixedMatch.Cursor.X:F0}, {fixedMatch.Cursor.Y:F0})・{_reference.AreaAt(fixedMatch.Cursor.X, fixedMatch.Cursor.Y) ?? "エリア不明"}（一致度 {fixedMatch.Score:F2}）。");
                }
                else
                {
                    _view = estimate * _referenceScale - Cursor;
                    _log("合わせ直せなかったので、今の見積もりのまま進みます。");
                }

                return;
            }
        }

        /// <summary>
        /// 画面に出ているエリア名（onlyArea を渡すとそのエリアだけ）の周りで、今の画面を地図画像から探す。
        /// 文字が無い・どこにも合わなければ null。
        /// </summary>
        private MapReferenceMatch? LocateByLabels(Frame current, string? onlyArea)
        {
            if (_reference is null)
            {
                return null;
            }

            IEnumerable<string> areas;
            if (onlyArea is not null)
            {
                areas = new[] { onlyArea };
            }
            else
            {
                if (_labels is null)
                {
                    return null;
                }

                areas = _labels.Read(current.Bgr, ShiftArea)
                    .Select(label => _reference.MatchLabel(label.Text))
                    .OfType<string>()
                    .Distinct()
                    .ToList();
            }

            MapReferenceMatch? best = null;
            foreach (string area in areas)
            {
                if (_reference.AreaCenter(area) is not Point2d center)
                {
                    continue;
                }

                // 文字はエリアの中にあり、画面はカーソルの周り ±(画面の大きさ) なので、エリアの広さ＋画面の半分まで探す。
                double radius = _reference.AreaRadius(area) + Math.Max(_options.ShiftWidth, _options.ShiftHeight) / 2.0 / _referenceScale;
                MapReferenceMatch match = _reference.Locate(current.Bgr, _options, center, radius, fixedScale: _referenceScale);
                if (match.Score >= _options.ReferenceLocateThreshold && (best is null || match.Score > best.Value.Score))
                {
                    best = match;
                }
            }

            return best;
        }

        /// <summary>地図画像の上での向き（北が上）を「北東」のような言葉にする。</summary>
        private static string DescribeDirection(Point2d delta)
        {
            if (Math.Abs(delta.X) < 1 && Math.Abs(delta.Y) < 1)
            {
                return "すぐそこ";
            }

            string[] names = { "東", "南東", "南", "南西", "西", "北西", "北", "北東" };
            double angle = Math.Atan2(delta.Y, delta.X) * 180 / Math.PI;
            int index = (int)Math.Round((angle + 360) % 360 / 45) % 8;
            return names[index];
        }

        /// <summary>
        /// 今の View の周り（地図画像で radius px）で、今の画面を地図画像から探して View を直す。
        /// 一致度が低ければ直さずに false。
        /// </summary>
        private bool RelocalizeOnReference(Frame current, double radius, out MapReferenceMatch match)
        {
            match = default;
            if (_reference is null)
            {
                return false;
            }

            Point2d near = (Cursor + _view) * (1 / _referenceScale);
            match = _reference.Locate(current.Bgr, _options, near, radius, _referenceScale);
            if (match.Score < _options.ReferenceLocateThreshold)
            {
                // 模様では合わないとき（海の近くなど）は、画面に見えるアイコンの並びで探す。
                if (LocateByVisibleIcons(current, near, radius * 1.5) is not { } byIcons)
                {
                    return false;
                }

                match = byIcons;
            }

            _view = match.Cursor * _referenceScale - Cursor;
            return true;
        }

        // ------------------------------------------------------------------
        // 目的地と地図の紐付け
        // ------------------------------------------------------------------

        /// <summary>
        /// 今の画面のカーソルが地図のどこにあるか。地図の中で今の画面を探し、近くのアイコン（40px 以内）も返す。
        /// 見つからなければ null。目的地の登録に使う。
        /// </summary>
        public static (Point2d Position, MapIcon? Icon, double Score)? LocateCursor(Mat frame, MapAtlas atlas, MapNavigationOptions options)
        {
            using Mat overview = DecodeOverview(atlas);
            if (overview.Empty())
            {
                return null;
            }

            using Mat gray = NavigationImages.ToBaseGray(frame);
            var area = new Rect(options.ShiftX, options.ShiftY, options.ShiftWidth, options.ShiftHeight);
            var exclude = new Rect(
                options.CursorX - options.CursorExcludeWidth / 2, options.CursorY - options.CursorExcludeHeight * 2 / 3,
                options.CursorExcludeWidth, options.CursorExcludeHeight);
            (Point2d view, double score) = MapVision.Localize(overview, gray, area, exclude, atlas.Scale);
            if (score < options.LocalizeThreshold)
            {
                return null;
            }

            var position = new Point2d(options.CursorX + view.X, options.CursorY + view.Y);
            return (position, atlas.NearestIcon(position.X, position.Y, 40), score);
        }

        /// <summary>
        /// 目的地の画像（カーソルの周り）を地図の縮小画像から探して、地図座標とアイコンを紐付ける。
        /// 地図を作る前に登録した目的地や、地図を作り直した後に使う。紐付けられたら true。
        /// </summary>
        public static bool LinkDestination(MapDestination destination, MapAtlas atlas, MapNavigationOptions options, double minimumScore = 0.5)
        {
            if (destination.TemplatePng.Length == 0)
            {
                return false;
            }

            using Mat overview = DecodeOverview(atlas);
            using Mat template = NavigationImages.DecodeGrayPng(destination.TemplatePng);
            if (overview.Empty() || template.Empty())
            {
                return false;
            }

            int scale = Math.Max(1, atlas.Scale);
            var size = new Size(Math.Max(8, template.Width / scale), Math.Max(8, template.Height / scale));
            using var small = new Mat();
            Cv2.Resize(template, small, size, 0, 0, InterpolationFlags.Area);
            using var mask = new Mat(size, MatType.CV_8UC1, Scalar.All(255));
            int hole = (options.CursorHoleSize + scale - 1) / scale;
            mask[new Rect((size.Width - hole) / 2, (size.Height - hole) / 2, hole, hole).Intersect(new Rect(0, 0, size.Width, size.Height))]
                .SetTo(Scalar.All(0));
            int label = Math.Min(options.LabelMaskHeight / scale + 1, size.Height / 3);
            mask[new Rect(0, 0, size.Width, label)].SetTo(Scalar.All(0));
            if (size.Width > overview.Width || size.Height > overview.Height)
            {
                return false;
            }

            using Mat prepared = MapVision.PrepareOverview(overview, 0, 0);
            using var result = new Mat();
            Cv2.MatchTemplate(prepared, small, result, TemplateMatchModes.CCoeffNormed, mask);
            Cv2.PatchNaNs(result, 0);
            Cv2.Threshold(result, result, 1.0, 1.0, ThresholdTypes.Trunc);
            Cv2.MinMaxLoc(result, out _, out double max, out _, out Point location);
            if (!double.IsFinite(max) || max < minimumScore)
            {
                return false;
            }

            double x = (location.X + size.Width / 2.0) * scale;
            double y = (location.Y + size.Height / 2.0) * scale;
            MapIcon? icon = atlas.NearestIcon(x, y, 40);
            SetMapPosition(destination, atlas, icon is null ? new Point2d(x, y) : new Point2d(icon.X, icon.Y), icon);
            return true;
        }

        public static void SetMapPosition(MapDestination destination, MapAtlas atlas, Point2d position, MapIcon? icon)
        {
            destination.MapX = Math.Round(position.X, 1);
            destination.MapY = Math.Round(position.Y, 1);
            destination.IconId = icon?.Id;
            destination.Block = atlas.BlockOf(position.X, position.Y);
        }

        public static Mat DecodeOverview(MapAtlas atlas) =>
            atlas.OverviewPng.Length == 0 ? new Mat() : Cv2.ImDecode(atlas.OverviewPng, ImreadModes.Grayscale);

        /// <summary>地図の確認用画像（縮小画像を 2 倍にして、ブロックの線とアイコン番号を描いたもの）。</summary>
        public static Mat RenderAtlas(MapAtlas atlas, IEnumerable<MapDestination> destinations)
        {
            using Mat overview = DecodeOverview(atlas);
            if (overview.Empty())
            {
                return new Mat();
            }

            double factor = 2.0 / atlas.Scale;
            using var big = new Mat();
            Cv2.Resize(overview, big, new Size(), 2, 2, InterpolationFlags.Linear);
            var image = new Mat();
            Cv2.CvtColor(big, image, ColorConversionCodes.GRAY2BGR);
            for (int i = 1; i < 3; i++)
            {
                int x = (int)(atlas.Width * i / 3.0 * factor);
                int y = (int)(atlas.Height * i / 3.0 * factor);
                Cv2.Line(image, new Point(x, 0), new Point(x, image.Height), new Scalar(0, 200, 255), 2);
                Cv2.Line(image, new Point(0, y), new Point(image.Width, y), new Scalar(0, 200, 255), 2);
            }

            for (int block = 1; block <= 9; block++)
            {
                int column = (block - 1) % 3;
                int row = (block - 1) / 3;
                var origin = new Point((int)(atlas.Width * column / 3.0 * factor) + 8, (int)(atlas.Height * row / 3.0 * factor) + 36);
                Cv2.PutText(image, block.ToString(), origin, HersheyFonts.HersheySimplex, 1.2, new Scalar(0, 200, 255), 3);
            }

            foreach (MapIcon icon in atlas.Icons)
            {
                var center = new Point((int)(icon.X * factor), (int)(icon.Y * factor));
                Cv2.Circle(image, center, 10, new Scalar(255, 160, 0), 2);
                Cv2.PutText(image, icon.Id.ToString(), center + new Point(12, -6), HersheyFonts.HersheySimplex, 0.6, new Scalar(255, 255, 255), 3);
                Cv2.PutText(image, icon.Id.ToString(), center + new Point(12, -6), HersheyFonts.HersheySimplex, 0.6, new Scalar(160, 60, 0), 1);
            }

            foreach (MapDestination destination in destinations.Where(destination => destination.HasMapPosition))
            {
                var center = new Point((int)(destination.MapX!.Value * factor), (int)(destination.MapY!.Value * factor));
                Cv2.Circle(image, center, 15, new Scalar(0, 0, 255), 3);
            }

            return image;
        }

        // ------------------------------------------------------------------
        // 共通
        // ------------------------------------------------------------------

        private void RequireIcons()
        {
            if (_icons.Count == 0)
            {
                throw new NavigationException(
                    $"そらをとぶアイコンの見本がありません。VisionTemplates/SV/{MapIconTemplate.DirectoryName} に PNG を置いてください。");
            }
        }

        /// <summary>
        /// 画面に見えるアイコン。カーソルと地名の札の辺りは、カーソルの絵をアイコンと取り違えやすいので除く
        /// （カーソルの真下＝ちょうど合っているアイコンだけは残す）。
        /// </summary>
        private List<DetectedIcon> Detect(Frame frame)
        {
            Rect exclude = CursorExclude;
            return MapVision.DetectIcons(frame.Bgr, _icons, ShiftArea, _options.IconMatchThreshold, _options.IconScales)
                .Where(icon => !exclude.Contains((int)icon.Center.X, (int)icon.Center.Y) ||
                               MapVision.Distance(icon.Center, Cursor) <= _options.Tolerance + 4)
                .ToList();
        }

        /// <summary>(dx, dy) の向き（-1, 0, 1）にスティックを全部倒して、wantPixels くらい動かす。View の変化量を返す。</summary>
        private Point2d Pulse(ref Frame current, int dx, int dy, double wantPixels, CancellationToken cancellationToken)
        {
            double length = Math.Sqrt(dx * dx + dy * dy);
            var direction = new Point2d(dx / length, dy / length);
            byte x = (byte)Math.Clamp(Math.Round(128 + direction.X * 127), 0, 255);
            byte y = (byte)Math.Clamp(Math.Round(128 + direction.Y * 127), 0, 255);
            return StickPulse(ref current, x, y, direction, wantPixels, true, cancellationToken);
        }

        private Point2d StickPulse(
            ref Frame current, byte x, byte y, Point2d direction, double wantPixels, bool full, CancellationToken cancellationToken)
        {
            double msPerPixel = full ? _fullMsPerPixel : _halfMsPerPixel;
            bool calibrated = full ? _fullCalibrated : _halfCalibrated;
            // 1 回で動かしすぎると、動いた量を正しく測れなくなる（測る範囲の半分を超えると向きを取り違える）ので抑える。
            double maxPixels = double.MaxValue;
            if (Math.Abs(direction.X) > 0.01)
            {
                maxPixels = Math.Min(maxPixels, _options.ShiftWidth * 0.33 / Math.Abs(direction.X));
            }

            if (Math.Abs(direction.Y) > 0.01)
            {
                maxPixels = Math.Min(maxPixels, _options.ShiftHeight * 0.33 / Math.Abs(direction.Y));
            }

            double pixels = Math.Min(wantPixels, maxPixels);
            int duration = (int)Math.Clamp(pixels * msPerPixel, 30, 2000);
            if (!calibrated)
            {
                // まだ速さが分からないうちは短く倒して測る。
                duration = Math.Min(duration, 150);
            }

            _io.SetLeftStick(x, y);
            try
            {
                _io.Wait(duration, cancellationToken);
            }
            finally
            {
                _io.Release();
            }

            _recording?.Add(new MapStep { X = x, Y = y, Milliseconds = duration });
            double expected = duration / msPerPixel;
            Frame next = CaptureWhenStill(current, true, cancellationToken);
            Point2d moved = MeasureViewChange(current, next, direction * expected, calibrated);
            current.Dispose();
            current = next;
            double along = moved.X * direction.X + moved.Y * direction.Y;
            _view += moved;

            // 速さの見直し。端で止まった（思ったより動かなかった）ときは見直さない。
            if (along > 10 && (!calibrated || along >= expected * 0.7))
            {
                double observed = duration / along;
                if (full)
                {
                    _fullMsPerPixel = _fullCalibrated ? Math.Clamp(_fullMsPerPixel * 0.5 + observed * 0.5, 0.05, 50) : Math.Clamp(observed, 0.05, 50);
                    _fullCalibrated = true;
                }
                else
                {
                    _halfMsPerPixel = _halfCalibrated ? Math.Clamp(_halfMsPerPixel * 0.5 + observed * 0.5, 0.05, 100) : Math.Clamp(observed, 0.05, 100);
                    _halfCalibrated = true;
                }
            }
            else if (along < -2 && !full)
            {
                // 行き過ぎた（または逆に動いた）ので弱める。
                _halfMsPerPixel = Math.Max(0.05, _halfMsPerPixel * 0.6);
            }

            return moved;
        }

        /// <summary>
        /// スティックやボタンの後、画面の動きが止まってから 1 枚取る。
        /// コントローラーの入力から画面（キャプチャ）に出るまでには遅れがあり、マップは離した後も少し滑るので、
        /// 決まった時間だけ待つと動いている途中の画面で位置を測ってしまう（判定のブレ）。
        /// expectMotion: 動いたはずのとき true。まだ動き始めていなければ、遅れの分だけ待つ。
        /// </summary>
        private Frame CaptureWhenStill(Frame before, bool expectMotion, CancellationToken cancellationToken)
        {
            if (!_options.WaitUntilStill)
            {
                _io.Wait(_options.SettleMilliseconds, cancellationToken);
                return Frame.Capture(_io, cancellationToken);
            }

            Rect area = ShiftArea;
            Rect exclude = CursorExclude;
            long start = _io.NowMilliseconds;
            int max = Math.Max(200, _options.StillMaxMilliseconds);
            // まだ動き始めない（入力の遅れ）とき、ここまでは待つ。測った止まるまでの時間があればそれを目安にする。
            double lagLimit = _settleMilliseconds > 0 ? Math.Min(max, _settleMilliseconds * 1.2 + 60) : Math.Min(max, 450);
            _io.Wait(Math.Min(_options.SettleMilliseconds, 60), cancellationToken);
            Frame previous = Frame.Capture(_io, cancellationToken);
            bool moved = !expectMotion || MeanDifference(before.Gray, previous.Gray, area, exclude) >= _options.StillThreshold;
            int still = 0;
            long elapsed = _io.NowMilliseconds - start;
            while (elapsed < max)
            {
                _io.Wait(30, cancellationToken);
                Frame next = Frame.Capture(_io, cancellationToken);
                double change = MeanDifference(previous.Gray, next.Gray, area, exclude);
                if (!moved && MeanDifference(before.Gray, next.Gray, area, exclude) >= _options.StillThreshold)
                {
                    moved = true;
                }

                previous.Dispose();
                previous = next;
                elapsed = _io.NowMilliseconds - start;
                if (change < _options.StillThreshold && (moved || elapsed >= lagLimit))
                {
                    if (++still >= 2)
                    {
                        break;
                    }
                }
                else
                {
                    still = 0;
                }
            }

            if (elapsed >= max && !_stillWarned)
            {
                _stillWarned = true;
                _log($"画面が {max}ms たっても止まりませんでした。StillThreshold（今は {_options.StillThreshold:F1}）を少し上げると早く進みます。");
            }
            else if (expectMotion && moved)
            {
                _settleMilliseconds = MapLearning.Blend(_settleMilliseconds, elapsed, _settleSamples < 3 ? 0.5 : 0.2);
                if (++_settleSamples == 3)
                {
                    _log($"スティックを離してから画面が止まるまで 約 {_settleMilliseconds:F0}ms です（入力・映像の遅れとマップの滑り込み）。");
                }
            }

            return previous;
        }

        /// <summary>今の画面を、動きが止まった後の画面に取り替える（ボタンを押した後など）。</summary>
        private void ReplaceWithStill(ref Frame current, CancellationToken cancellationToken)
        {
            Frame next = CaptureWhenStill(current, false, cancellationToken);
            current.Dispose();
            current = next;
        }

        /// <summary>
        /// 2 枚の画面の間で View がどれだけ変わったか（マップの絵の動きの逆向き）。
        /// 画面がほとんど変わっていなければ 0（マップの端）。
        /// 位相限定相関の答え（測る範囲の幅・高さごとに同じ答えになるので、ずらした候補も）と、
        /// 倒した時間からの見積もりの近くを探した答えのうち、前後の画面が一番よく重なるものを選ぶ。
        /// どれも重ならなければ見積もりを使う。
        /// </summary>
        private Point2d MeasureViewChange(Frame before, Frame after, Point2d estimatedMove, bool calibrated)
        {
            Rect area = ShiftArea;
            Rect exclude = CursorExclude;
            if (MeanDifference(before.Gray, after.Gray, area, exclude) < 0.8)
            {
                // 画面がほとんど変わらない: マップの端か、模様の無い海の上。地図画像で海の上なら、倒した時間の分だけ動いたとみなす。
                Point2d here = CursorOnReference;
                return _reference is not null && _reference.IsWater(here.X, here.Y) ? estimatedMove : new Point2d();
            }

            // ここから先は「マップの絵の動き」（View の変化の逆向き）で考える。
            var estimatedShift = new Point2d(-estimatedMove.X, -estimatedMove.Y);
            var candidates = new List<Point2d>();
            (Point2d phase, _) = MapVision.MeasureShift(before.Gray, after.Gray, area, exclude);
            foreach (int kx in new[] { -1, 0, 1 })
            {
                foreach (int ky in new[] { -1, 0, 1 })
                {
                    candidates.Add(new Point2d(phase.X + kx * area.Width, phase.Y + ky * area.Height));
                }
            }

            double estimatedLength = Math.Sqrt(estimatedShift.X * estimatedShift.X + estimatedShift.Y * estimatedShift.Y);
            int radius = (int)Math.Clamp(calibrated ? estimatedLength * 0.5 + 30 : estimatedLength * 1.5 + 60, 30, 200);
            if (MapVision.MatchAround(before.Gray, after.Gray, area, exclude, estimatedShift, radius) is { } around)
            {
                candidates.Add(around.Shift);
            }

            // 重なりの一致度は半分の大きさで比べる（軽くするため）。見積もりから離れた答えほど少し割り引く。
            using var smallBefore = new Mat();
            using var smallAfter = new Mat();
            Cv2.Resize(before.Gray, smallBefore, new Size(), 0.5, 0.5, InterpolationFlags.Area);
            Cv2.Resize(after.Gray, smallAfter, new Size(), 0.5, 0.5, InterpolationFlags.Area);
            var smallArea = new Rect(area.X / 2, area.Y / 2, area.Width / 2, area.Height / 2);
            var smallExclude = new Rect(exclude.X / 2, exclude.Y / 2, exclude.Width / 2, exclude.Height / 2);
            Point2d best = estimatedShift;
            double bestValue = 0.3;
            double scale = Math.Max(estimatedLength, 60);
            foreach (Point2d candidate in candidates)
            {
                double score = MapVision.OverlapScore(smallBefore, smallAfter, smallArea, smallExclude, candidate * 0.5);
                double off = Distance(candidate, estimatedShift) / scale;
                double value = score - (calibrated ? 0.25 : 0.05) * off * off;
                if (value > bestValue)
                {
                    best = candidate;
                    bestValue = value;
                }
            }

            if (best == estimatedShift)
            {
                _log($"マップの動いた量を測れなかったので、倒した時間から見積もります（{estimatedLength:F0}px）。");
            }

            return new Point2d(-best.X, -best.Y);
        }

        private static double Distance(Point2d a, Point2d b) => MapVision.Distance(a, b);

        private static double MeanDifference(Mat a, Mat b, Rect area, Rect exclude)
        {
            // 映像のざらつきで「変わった」と見ないよう、ぼかしてから比べる。
            using var diff = new Mat();
            using var regionA = new Mat(a, area);
            using var regionB = new Mat(b, area);
            using var blurA = new Mat();
            using var blurB = new Mat();
            Cv2.GaussianBlur(regionA, blurA, new Size(0, 0), 2.5);
            Cv2.GaussianBlur(regionB, blurB, new Size(0, 0), 2.5);
            Cv2.Absdiff(blurA, blurB, diff);
            Rect local = new Rect(exclude.X - area.X, exclude.Y - area.Y, exclude.Width, exclude.Height)
                .Intersect(new Rect(0, 0, area.Width, area.Height));
            if (local.Width > 0 && local.Height > 0)
            {
                diff[local].SetTo(Scalar.All(0));
            }

            return Cv2.Mean(diff).Val0;
        }

        /// <summary>1 枚の画面（1280x720 の BGR とグレースケール）。</summary>
        private sealed class Frame : IDisposable
        {
            private Frame(Mat bgr, Mat gray)
            {
                Bgr = bgr;
                Gray = gray;
            }

            public Mat Bgr { get; }
            public Mat Gray { get; }

            public static Frame Capture(IMapController io, CancellationToken cancellationToken)
            {
                using Mat raw = io.CaptureFrame(cancellationToken);
                Mat bgr = MapVision.ToBaseBgr(raw);
                return new Frame(bgr, MapVision.ToGray(bgr));
            }

            public void Dispose()
            {
                Bgr.Dispose();
                Gray.Dispose();
            }
        }
    }
}
