using System.Diagnostics;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.BlueberryQuests;
using AutoGameApprication.Controller;
using AutoGameApprication.EggHatching;
using AutoGameApprication.FieldSearch;
using OpenCvSharp;

namespace AutoGameApprication.Navigation
{
    // マップのテラスタルに旗を立てて、そこまでフィールドを移動する。
    public sealed partial class NavigationRunner
    {
        /// <summary>A を押した後のメニューの行が出る範囲（カーソルは画面の真ん中）。</summary>
        private static readonly Rect MapMenuArea = new(655, 340, 330, 250);

        /// <summary>
        /// 一番近いテラスタル（type を渡すとそのタイプ）に旗を立て、そこまで移動する。着いたら結晶の前で止まる（調べない）。
        /// 途中で戦闘になったら、始まりの演出を全部見て色違いでないと分かった時だけ逃げて続ける。それ以外は逃げずに止める。
        /// </summary>
        public void GoToTerastal(string? type, TravelStyle style, GameSettings settings, CancellationToken cancellationToken)
        {
            (Point2d toTarget, string kind) = FlagTerastal(type, cancellationToken);
            List<MapIconTemplate> icons = MapIconTemplate.LoadDefault(allLockIcons: true).Where(icon => icon.Name == kind).ToList();
            var battle = new HatchStepRunner(_controller, _copyLatestFrame, _analyzer as TemplateVisionAnalyzer, WindowsOcrLabelReader.Shared, settings, _profile, _log);
            var pad = new FieldPad(this);
            var traveler = new FieldTraveler(pad, _log)
            {
                Style = style,
                Interrupted = (left, token) =>
                {
                    if (!battle.IsBattle(token))
                    {
                        return false;
                    }

                    if (pad.Encounter.LooksShiny)
                    {
                        throw new NavigationException($"色違いかもしれないポケモンとの戦闘になったので、逃げずに止めました（黄色い星 {pad.Encounter.Brightest:P2}）。画面を確かめてください。");
                    }

                    // 黄色い砂地などで、戦闘の直前のフィールドが見張りに見えていなければ、始まりの時刻がずれていて当てにできない。
                    if (!pad.Encounter.SawIntro || Math.Abs(left - pad.LastBrightField) > 1000)
                    {
                        throw new NavigationException("途中でポケモンとの戦闘になりました。始まりの演出を見られず、色違いかどうか分からないので、逃げずに止めました。");
                    }

                    _log($"色違いの演出はありませんでした（黄色い星 {pad.Encounter.Brightest:P2}）。");
                    try
                    {
                        battle.EscapeQuickly(token);
                        return true;
                    }
                    catch (HatchStepException exception)
                    {
                        throw new NavigationException(exception.Message);
                    }
                },
                Remeasure = MeasureFlag,
                Crystals = (screen, north) => MinimapView.FindCrystals(screen, north, icons)
            };
            traveler.Travel(toTarget, cancellationToken);
            _log("テラスタルに着きました。");
        }

        /// <summary>旗を立ててマップを閉じ、主人公から結晶までの向きと長さ（ミニマップの px）と、結晶の見本の名前を返す。</summary>
        public (Point2d ToTarget, string Kind) FlagTerastal(string? type, CancellationToken cancellationToken)
        {
            OpenMapAndZoom(cancellationToken);
            (DetectedIcon icon, Point2d fromPlayer) = CreateNavigator().AlignToTerastal(type, cancellationToken);
            SetFlag(cancellationToken);
            _log($"{MapTerastal.NameOf(icon.Kind)}のテラスタルに旗を立てました。");
            CloseMap(cancellationToken);
            return (fromPlayer * MinimapView.PixelsPerMapPixel, icon.Kind);
        }

        /// <summary>カーソルの所に旗を立てる。印の上ではメニューが出ることがあるので、「目的地に設定する」を選ぶ。</summary>
        private void SetFlag(CancellationToken cancellationToken)
        {
            bool chosen = false;
            Press(SwitchButton.A, 100, 900, cancellationToken);
            for (int attempt = 0; attempt < 8; attempt++)
            {
                using Mat frame = WaitFrame(cancellationToken);
                using Mat screen = MapVision.ToBaseBgr(frame);
                if (SelectedRow(screen) is not { } selected)
                {
                    // 立てた旗には虫めがねのカーソルが重なるので、絵では確かめない。
                    // もう一度 A を押して、メニューに「解除」が出れば立っている。
                    if (chosen)
                    {
                        Press(SwitchButton.A, 100, 900, cancellationToken);
                    }
                    else
                    {
                        Sleep(300, cancellationToken);
                    }

                    continue;
                }

                List<MapLabel> rows = WindowsOcrLabelReader.Shared.IsAvailable
                    ? WindowsOcrLabelReader.Shared.Read(screen, MapMenuArea).ToList()
                    : throw new NavigationException("文字認識が使えないので、マップのメニューを選べません。");
                if (rows.Any(row => row.Text.Contains("解除", StringComparison.Ordinal)))
                {
                    if (!chosen)
                    {
                        _log("もう旗が立っています。");
                    }

                    Press(SwitchButton.B, 100, 700, cancellationToken);
                    return;
                }

                // ふりがなで読み違えることがあるので、どちらかが読めればよい。
                MapLabel wanted = rows.FirstOrDefault(row => row.Text.Contains("設定", StringComparison.Ordinal) || row.Text.Contains("目的", StringComparison.Ordinal));
                if (wanted.Text is null)
                {
                    Sleep(300, cancellationToken);
                    continue;
                }

                double difference = wanted.Center.Y - selected;
                if (Math.Abs(difference) < 20)
                {
                    Press(SwitchButton.A, 100, 900, cancellationToken);
                    chosen = true;
                }
                else
                {
                    Press(difference > 0 ? SwitchButton.DpadDown : SwitchButton.DpadUp, 100, 400, cancellationToken);
                }
            }

            throw new NavigationException("テラスタルに旗を立てられませんでした。");
        }

        /// <summary>メニューで選んでいる行（黄色）の真ん中の高さ。メニューが出ていなければ null。</summary>
        private static double? SelectedRow(Mat screen)
        {
            using var area = new Mat(screen, MapMenuArea);
            using var hsv = new Mat();
            using var yellow = new Mat();
            using var rows = new Mat();
            Cv2.CvtColor(area, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(20, 180, 180), new Scalar(30, 255, 255), yellow);
            Cv2.Reduce(yellow, rows, ReduceDimension.Column, ReduceTypes.Avg, MatType.CV_32F);
            double sum = 0;
            int count = 0;
            for (int y = 0, height = rows.Rows; y < height; y++)
            {
                if (rows.At<float>(y, 0) > 255 * 0.35)
                {
                    sum += y;
                    count++;
                }
            }

            return count >= 15 ? MapMenuArea.Y + sum / count : null;
        }

        private void CloseMap(CancellationToken cancellationToken)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                Press(SwitchButton.B, 100, 300, cancellationToken);
                for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 2500; Sleep(100, cancellationToken))
                {
                    using Mat frame = WaitFrame(cancellationToken);
                    if (FieldScreen.IsBrightField(frame))
                    {
                        Sleep(300, cancellationToken);
                        return;
                    }
                }
            }

            throw new NavigationException("マップを閉じてもフィールドの画面になりません。");
        }

        /// <summary>マップを開き直して、主人公から旗までの向きと長さ（ミニマップの px）を測る。</summary>
        private Point2d? MeasureFlag(CancellationToken cancellationToken)
        {
            OpenMapAndZoom(cancellationToken);
            Point2d? flag = CreateNavigator().FlagFromPlayer(cancellationToken);
            CloseMap(cancellationToken);
            return flag is { } found ? found * MinimapView.PixelsPerMapPixel : null;
        }

        private sealed class FieldPad : IFieldPad
        {
            private readonly NavigationRunner _runner;

            public FieldPad(NavigationRunner runner)
            {
                _runner = runner;
            }

            /// <summary>戦闘の始まりに、色違いの演出が出るかを見張る。</summary>
            public EncounterWatcher Encounter { get; } = new();

            public long LastBrightField { get; private set; } = long.MinValue / 2;

            public long NowMilliseconds => (long)Stopwatch.GetElapsedTime(0).TotalMilliseconds;

            public void Send(ushort buttons, byte leftX, byte leftY, byte rightX) =>
                _runner._controller.SendAutomaticReport(buttons, leftX: leftX, leftY: leftY, rightX: rightX);

            public void Release() => _runner._controller.ReleaseAutomaticInputs();

            public void Wait(int milliseconds, CancellationToken cancellationToken) => Sleep(milliseconds, cancellationToken);

            public Mat Capture(CancellationToken cancellationToken)
            {
                using Mat frame = _runner.WaitFrame(cancellationToken);
                Mat screen = MapVision.ToBaseBgr(frame);
                long now = NowMilliseconds;
                Encounter.Add(screen, now);
                if (FieldScreen.IsBrightField(screen))
                {
                    LastBrightField = now;
                }

                return screen;
            }
        }
    }
}
