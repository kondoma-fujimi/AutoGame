using System.IO;
using AutoGameApprication.Automation;
using AutoGameApprication.Controller;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    // 止まった時の動き。
    //  1. 読み違いやボタンが効かなかった時（HatchStepException）: 画面を閉じて同じ工程をやり直す（StepRetryLimit 回まで）。
    //  2. 道に迷った時・孵化が進まない時（HatchRestartException / NavigationException、やり直しても直らない 1）:
    //     そらをとぶで町へ戻り、その回をやり直す（RestartLimit 回まで）。受け取ったタマゴと手持ちはそのまま使う。
    //  3. 色違い・取り違えのおそれ・設定の誤りなど（HatchStopException）: 何も押さずに止める。
    public sealed partial class HatchStepRunner
    {
        /// <summary>止まった時のやり直しで、そらをとぶで町（ポケモンセンターの前）へ来たところか。</summary>
        private bool _flewForHatch;

        /// <summary>同じ場所で続けて走った回数。</summary>
        private int _batchesAtSpot;

        /// <summary>この実行で、町へ戻ってやり直した回数。</summary>
        public int Restarts { get; private set; }

        /// <summary>今実行している工程。</summary>
        public GameState CurrentStep { get; private set; } = GameState.FlyToTown;

        /// <summary>
        /// start から Completed まで工程を続けて実行する。止まった時は理由に合わせてやり直し、やり直せない時は例外を投げる。
        /// </summary>
        public GameState RunAll(GameState start, CancellationToken cancellationToken, Action<GameState>? onStep = null, Action<string>? onRecover = null)
        {
            GameState state = start;
            var retries = new Dictionary<GameState, int>();
            int restartsInRow = 0;
            if (CloseScreensFirst)
            {
                CloseScreensBeforeStart(cancellationToken);
            }

            if (WriteReportFirst)
            {
                WriteReportOrStop(cancellationToken);
            }

            while (state != GameState.Completed)
            {
                CurrentStep = state;
                onStep?.Invoke(state);
                try
                {
                    state = PauseOrContinue(state, cancellationToken);
                    GameState next = Run(state, cancellationToken);
                    retries.Remove(state);
                    if (state is GameState.WaitEggGeneration or GameState.Hatching)
                    {
                        // 先へ進めたので、町からのやり直しの回数は数え直す（長く動かす間の、関係の無い失敗を足し合わせないため）。
                        restartsInRow = 0;
                    }

                    state = next;
                    continue;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (HatchStopException)
                {
                    throw;
                }
                catch (BroughtFromHomeException)
                {
                    retries.Clear();
                    state = GameState.FlyToTown;
                }
                catch (Exception exception) when (exception is HatchStepException or NavigationException)
                {
                    HatchFailureKind kind = exception is HatchStepException step ? step.Kind : HatchFailureKind.Restart;
                    if (state == GameState.Hatching)
                    {
                        // 孵化の途中で止まった時は、手持ちのタマゴの数が分からなくなるので、町へ戻って色違いの確認からやり直す。
                        kind = HatchFailureKind.Restart;
                    }

                    int tried = retries.GetValueOrDefault(state);
                    if (kind == HatchFailureKind.Retry && tried < Math.Max(0, S.StepRetryLimit))
                    {
                        retries[state] = tried + 1;
                        _log($"「{DisplayName(state)}」で止まりました（{exception.Message}）。画面を閉じて、この工程をやり直します（{tried + 1}/{S.StepRetryLimit} 回目）。");
                        onRecover?.Invoke($"「{DisplayName(state)}」で止まったので、この工程をやり直します（{tried + 1}/{S.StepRetryLimit} 回目）: {exception.Message}");
                        RecoverToField(cancellationToken);
                        continue;
                    }

                    if (restartsInRow >= Math.Max(0, S.RestartLimit))
                    {
                        throw new HatchStopException($"「{DisplayName(state)}」で止まり、町からのやり直しも {S.RestartLimit} 回しても進みませんでした: {exception.Message}");
                    }

                    Restarts++;
                    restartsInRow++;
                    retries.Clear();
                    _log($"「{DisplayName(state)}」で止まりました（{exception.Message}）。町へ戻ってやり直します（{restartsInRow}/{S.RestartLimit} 回目）。");
                    onRecover?.Invoke($"「{DisplayName(state)}」で止まったので、町へ戻ってやり直します（{restartsInRow}/{S.RestartLimit} 回目）: {exception.Message}");
                    RecoverToField(cancellationToken);
                    state = PrepareRestart(state, cancellationToken);
                }
            }

            return state;
        }

        /// <summary>町からやり直す準備をして、やり直す工程を返す。受け取ったタマゴ・手持ち・孵化前の手持ちの記録はそのまま。</summary>
        private GameState PrepareRestart(GameState failed, CancellationToken cancellationToken)
        {
            switch (failed)
            {
                case GameState.WaitEggGeneration:
                    // 前はピクニックのまま待つ所からやり直していたが、始めた場所がずれていると何度やっても届かない（2027-01-02 に 12 回続けて失敗）。
                    // もう受け取ったタマゴがあれば孵化へ進み、無ければ、ピクニックを終えて、町へ飛んで食事からやり直す。
                    if (_eggsThisPower > 0)
                    {
                        _log($"受け取ったタマゴ {_eggsThisPower} 個の孵化へ進みます。");
                        return GameState.SetupParty;
                    }

                    _atBasket = false;
                    _atTownStart = false;
                    _atHatchSpot = false;
                    QuitPicnicIfOpen(cancellationToken);
                    return GameState.FlyToTown;
                case GameState.SetupParty:
                case GameState.PrepareHatching:
                    // ボックスの操作だけなので、移動はせずにその場でやり直す。
                    return GameState.SetupParty;
                case GameState.Hatching:
                case GameState.CheckShiny:
                case GameState.RefillEgg:
                    // 孵ったポケモンを確かめてから続ける。走る場所へは、そらをとぶで町へ戻ってから歩く。
                    if (failed == GameState.Hatching)
                    {
                        FlyToTownForHatch(cancellationToken);
                        _atHatchSpot = false;
                    }

                    EggsInParty = -1;
                    return GameState.CheckShiny;
                default:
                    _atTownStart = false;
                    _atHatchSpot = false;
                    return GameState.FlyToTown;
            }
        }

        /// <summary>
        /// 開いている画面を閉じてフィールドへ戻す。会話やお店のメニューは B で閉じる（注文や購入はしない）。戦闘中なら逃げる。
        /// ピクニック中ならそのままにする。
        /// </summary>
        private void RecoverToField(CancellationToken cancellationToken)
        {
            _controller.ReleaseAutomaticInputs();
            int unknownPresses = 0;
            for (int i = 0; i < 8; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (EscapeIfInBattle(cancellationToken))
                {
                    continue;
                }

                GameScreen screen = Analyze(cancellationToken).Screen;
                string dialog = _ocr is null ? string.Empty : ReadDialog(cancellationToken, picnic: screen == GameScreen.Picnic);
                bool dialogOpen = LooksLikeName(dialog);
                if (screen == GameScreen.Picnic && !dialogOpen)
                {
                    return;
                }

                if (screen is GameScreen.Box or GameScreen.MainMenu or GameScreen.Map or GameScreen.RestaurantMenu or GameScreen.PokemonSummary || dialogOpen)
                {
                    Press(SwitchButton.B, 900, dialogOpen ? "会話やメニューを閉じる（注文や購入はしない）" : "画面を閉じる", cancellationToken, confirm: false);
                    continue;
                }

                if (screen == GameScreen.Unknown && unknownPresses++ < 3)
                {
                    // お店の品物の一覧など、判定できない画面かもしれない。B は注文や購入をしない。
                    Press(SwitchButton.B, 900, "判定できない画面を閉じる", cancellationToken, confirm: false);
                    continue;
                }

                return;
            }

            _log("B を押しても閉じない画面があります。このまま続けます。");
        }

        /// <summary>
        /// 走っている間に進まなくなった時（店員との会話が開いた、1 匹も孵らないなど）。
        /// 会話を B で閉じ（注文や購入はしない）、そらをとぶで町へ戻って走る場所へ歩き直す。
        /// 店の中などでそらをとぶが使えない時は、来た方へ少し戻ってからもう一度飛ぶ。
        /// </summary>
        /// <returns>戻した後に数え直した、手持ちに残っているタマゴの数。</returns>
        private int RecoverWhileHatching(string reason, CancellationToken cancellationToken)
        {
            _log($"走っている間に進まなくなりました（{reason}）。会話を閉じて、そらをとぶで町へ戻ります。");
            RecoverToField(cancellationToken);
            // 孵る場面と重なって数え損ねることがあるので、手持ちのタマゴを数え直す。
            int remaining = CountEggsInParty(cancellationToken);
            FlyToTownForHatch(cancellationToken);
            _flewForHatch = false;
            PlayHatchRouteFromTown(cancellationToken);
            _atHatchSpot = true;
            _batchesAtSpot = 0;
            return remaining;
        }

        /// <summary>そらをとぶで町へ戻る。飛べなければ、来た方（下）へ少し歩いてから B で画面を閉じ、もう一度飛ぶ。</summary>
        private void FlyToTownForHatch(CancellationToken cancellationToken)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    FlyToTownStart(CreateNavigationRunner(), cancellationToken);
                    _flewForHatch = true;
                    return;
                }
                catch (Exception exception) when (attempt == 0 && exception is HatchStepException or NavigationException && exception is not HatchStopException)
                {
                    _log($"そらをとぶで戻れませんでした（{exception.Message}）。店の中などかもしれないので、来た方へ少し歩いてからもう一度飛びます。");
                    RecoverToField(cancellationToken);
                    try
                    {
                        _controller.SendAutomaticReport(0, leftX: 0x80, leftY: 0xFF, rightX: 0x80, rightY: 0x80);
                        Sleep(1500, cancellationToken);
                    }
                    finally
                    {
                        _controller.ReleaseAutomaticInputs();
                    }

                    RecoverToField(cancellationToken);
                }
            }

            throw new HatchRestartException("そらをとぶで町へ戻れませんでした。");
        }

        /// <summary>そらをとぶで着いたポケモンセンターの前から、走り回る場所へ歩く（ルートが無ければその場で走る）。</summary>
        private void PlayHatchRouteFromTown(CancellationToken cancellationToken)
        {
            _atTownStart = false;
            if (string.IsNullOrWhiteSpace(S.HatchRoute))
            {
                return;
            }

            MovementRoute route = _settings.Navigation.FindRoute(S.HatchRoute)
                ?? throw new HatchStopException($"キャラクター移動にルート「{S.HatchRoute}」がありません。");
            Confirm($"ルート「{route.Name}」で走り回る場所（ベイクタウンの中など）へ歩く", cancellationToken);
            CreateNavigationRunner().PlayRoute(route, cancellationToken);
        }

        /// <summary>
        /// 止まった時の記録用に、今の画面の種類と画像を残す（画像のパスを返す。保存できなければ null）。止まった後に呼ぶので、取り消しは見ない。
        /// </summary>
        public (string Screen, string? ImagePath) CaptureForReport(string folder)
        {
            try
            {
                string screen = Analyze(CancellationToken.None).Screen.ToString();
                using Mat frame = CaptureBase(CancellationToken.None);
                return SaveForReport(frame, screen, folder);
            }
            catch (Exception exception)
            {
                _log($"止まった時の画面を残せませんでした（{exception.Message}）。");
                return ("不明", null);
            }
        }

        private (string Screen, string? ImagePath) SaveForReport(Mat frame, string screen, string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder, $"hatch_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                return Cv2.ImWrite(path, frame) ? (screen, path) : (screen, null);
            }
            catch (Exception exception)
            {
                _log($"画面を残せませんでした（{exception.Message}）。");
                return (screen, null);
            }
        }

        /// <summary>止めずに知らせたいこと（バスケットが続けて空など）を、状態のファイルと通知へ書き出す。失敗しても孵化は続ける。</summary>
        private void Warn(string reason, string kind = "warning", (string Screen, string? ImagePath)? report = null)
        {
            try
            {
                (string screen, string? image) = report ?? CaptureForReport(HatchStatusReporter.ImageFolder);
                HatchStatusReporter.Write(new HatchStatus("warning", reason, kind, DisplayName(CurrentStep), screen, HatchedTotal, Restarts, image, DateTime.Now));
            }
            catch (Exception exception)
            {
                _log($"お知らせを書き出せませんでした（{exception.GetType().Name}）。孵化は続けます。");
            }
        }
    }
}
