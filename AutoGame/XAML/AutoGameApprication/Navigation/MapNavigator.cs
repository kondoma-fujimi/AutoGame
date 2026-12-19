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
    public sealed class MapNavigator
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

        public MapNavigator(
            IMapController io, MapNavigationOptions options, IReadOnlyList<MapIconTemplate> icons, Action<string> log, IMapLabelReader? labels = null)
        {
            _labels = labels is { IsAvailable: true } ? labels : null;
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

        private Point2d Cursor => new(_options.CursorX, _options.CursorY);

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
                    OverviewPng = overview.ImEncode(".png")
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
        private bool MoveCursorTo(Point2d target, ref Frame current, CancellationToken cancellationToken)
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
                .Any(icon => MapVision.Distance(icon.Center, Cursor) <= _options.Tolerance + 6);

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
                _io.Wait(i == 0 ? _options.SettleMilliseconds : 150, cancellationToken);
                current.Dispose();
                current = Frame.Capture(_io, cancellationToken);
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
            string? targetArea = destination.Area ?? reference.AreaAt(targetOnReference.X, targetOnReference.Y);
            Frame current = Frame.Capture(_io, cancellationToken);
            try
            {
                _reference = reference;
                _referenceScale = _options.ReferenceScale > 0 ? _options.ReferenceScale : 4.4;
                _confirmedLabels.Clear();
                MapReferenceMatch match = default;
                if (_options.ReferenceFindPlayer && FindPlayerOnOverview(ref current, cancellationToken) is Point2d player)
                {
                    // 全体図で見つけた現在地の周りだけで、今の画面を地図画像から探す（似た場所との取り違えが無い）。
                    match = reference.Locate(current.Bgr, _options, player, 60);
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
                    match = reference.Locate(current.Bgr, _options);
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

                _log("目的地が画面に入りました。そらをとぶアイコンにカーソルを合わせます。");
                if (!MoveCursorTo(target, ref current, cancellationToken))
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
            }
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
                    if (lost > 0 || _reference!.IsWater(CursorOnReference.X, CursorOnReference.Y))
                    {
                        route = RecoverToLand(lastGood, targetOnReference, ref recoveries, ref current, cancellationToken);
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
                        route = RecoverToLand(lastGood, targetOnReference, ref recoveries, ref current, cancellationToken);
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

        /// <summary>今のカーソルの地図画像での位置（見積もり）。</summary>
        private Point2d CursorOnReference => (Cursor + _view) * (1 / _referenceScale);

        /// <summary>今の位置から目的地までの、なるべく陸を通るルートを作り、通るエリアと最初の方角をログに出す。</summary>
        private List<Point2d> PlanRoute(Point2d targetOnReference)
        {
            Point2d from = CursorOnReference;
            List<Point2d> route = _reference!.PlanRoute(from, targetOnReference);
            List<string> areas = _reference.AreasAlong(from, route);
            _log($"ルート: {string.Join(" → ", areas)}（曲がり角 {route.Count - 1} か所）。最初は{DescribeDirection(route[0] - from)}へ進みます。");
            return route;
        }

        /// <summary>
        /// 海の上などで位置が分からなくなったとき、最後に位置が分かった陸（無ければ一番近い陸）へ戻り、
        /// 位置を確かめ直してから、目的地までのルートを作り直す。3 回戻っても駄目なら NavigationException。
        /// </summary>
        private List<Point2d> RecoverToLand(
            Point2d? lastGood, Point2d targetOnReference, ref int recoveries, ref Frame current, CancellationToken cancellationToken)
        {
            if (++recoveries > 3)
            {
                throw new NavigationException("海の上で位置が分からなくなり、陸へ 3 回戻っても位置を確かめられませんでした。");
            }

            Point2d estimate = CursorOnReference;
            Point2d land = lastGood ?? _reference!.NearestLand(estimate);
            _log($"海の上などで位置が分からなくなりました（見積もり 地図画像の {estimate.X:F0}, {estimate.Y:F0}）。" +
                 $"陸の ({land.X:F0}, {land.Y:F0}) へ戻ります。");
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

        /// <summary>画面に見えるそらをとぶアイコンの並びから、地図画像での位置を探す（near を渡すとその周り radius だけ）。</summary>
        private MapReferenceMatch? LocateByVisibleIcons(Frame current, Point2d? near, double radius)
        {
            List<DetectedIcon> visible = MapVision.DetectIcons(current.Bgr, _icons, ShiftArea, _options.IconMatchThreshold, _options.IconScales);
            return _reference!.LocateByIcons(
                visible, Cursor, _referenceScale, near is null ? _options.ReferenceScaleTolerance : 0.02, near, radius, near is null ? 3 : 2);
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
                List<TimedButton> zoomBack = _options.ZoomSequence
                    .AsEnumerable().Reverse().TakeWhile(button => button.Button == AutoGameApprication.Controller.SwitchButton.ZR).ToList();
                foreach (TimedButton button in zoomBack.Count > 0 ? zoomBack : _options.ReferenceOverviewReturn)
                {
                    _io.Press(button.Button, button.PressMilliseconds, button.WaitAfterMilliseconds, cancellationToken);
                }

                current.Dispose();
                current = Frame.Capture(_io, cancellationToken);
            }

            return found;
        }

        /// <summary>
        /// 目的地の近くで 1 段拡大して（ReferenceFinalZoom）、拡大後の倍率で地図画像と合わせ直す。
        /// 拡大はカーソルを中心に行われる想定だが、ずれても周りを探して合わせる。
        /// </summary>
        private void ZoomForFinish(ref Frame current, CancellationToken cancellationToken)
        {
            Point2d cursorOnReference = (Cursor + _view) * (1 / _referenceScale);
            _log($"目的地の近くに着いたので、1 段拡大して位置を合わせ直します（{MapNavigationOptions.FormatButtonSequence(_options.ReferenceFinalZoom)}）。");
            foreach (TimedButton button in _options.ReferenceFinalZoom)
            {
                _io.Press(button.Button, button.PressMilliseconds, button.WaitAfterMilliseconds, cancellationToken);
            }

            current.Dispose();
            current = Frame.Capture(_io, cancellationToken);
            MapReferenceMatch match = _reference!.Locate(
                current.Bgr, _options, cursorOnReference, 60, baseScaleOverride: _options.ReferenceFinalScale);
            if (match.Score < _options.ReferenceLocateThreshold)
            {
                throw new NavigationException(
                    $"拡大した後のマップ画面が地図画像のどこか分かりません（一致度 {match.Score:F2}）。ReferenceFinalScale（今は {_options.ReferenceFinalScale:F2}）を確かめてください。");
            }

            _referenceScale = match.Scale;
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

                _log($"画面の「{MapReference.NormalizeLabel(label.Text)}」（{area}）の文字の場所が、今の位置から見積もった場所と合いません。" +
                     $"{area} の周りで地図画像と合わせ直します。");
                if (LocateByLabels(current, area) is { } fixedMatch)
                {
                    _view = fixedMatch.Cursor * _referenceScale - Cursor;
                    _log($"位置を直しました: 地図画像の ({fixedMatch.Cursor.X:F0}, {fixedMatch.Cursor.Y:F0})・{_reference.AreaAt(fixedMatch.Cursor.X, fixedMatch.Cursor.Y) ?? "エリア不明"}（一致度 {fixedMatch.Score:F2}）。");
                }
                else
                {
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

            _io.Wait(_options.SettleMilliseconds, cancellationToken);
            double expected = duration / msPerPixel;
            Frame next = Frame.Capture(_io, cancellationToken);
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
