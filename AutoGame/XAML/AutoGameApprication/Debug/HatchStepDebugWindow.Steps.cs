using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using AutoGameApprication.EggHatching;
using AutoGameApprication.Navigation;
using AutoGameApprication.PokemonData;
using AutoGameApprication.Projects;
using OpenCvSharp;
using Window = System.Windows.Window;

namespace AutoGameApprication
{
    // 「工程ごとの実行」タブ。工程（GameState）を選んで、その工程の設定を入力し、
    // 今の画面の判定を確かめたり、HatchStepRunner で操作と判定を実行したりする。
    public partial class HatchStepDebugWindow
    {
        private static readonly Brush InvalidBrush = new SolidColorBrush(Color.FromRgb(0xC0, 0x39, 0x2B));
        private static readonly SwitchButton[] SelectableButtons =
        {
            SwitchButton.A, SwitchButton.B, SwitchButton.X, SwitchButton.Y, SwitchButton.L, SwitchButton.R,
            SwitchButton.ZL, SwitchButton.ZR, SwitchButton.Plus, SwitchButton.Minus
        };

        private readonly DispatcherTimer _inspectTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly Action? _eggSettingsChanged;
        private CancellationTokenSource? _runCancellation;
        private TaskCompletionSource<bool>? _pendingConfirm;
        private GameState? _runningStep;
        private long _inspectFrameNumber;
        private bool _inspecting;

        private GameSettings Settings => _mainWindow.Settings;
        private EggHatchSettings Egg => Settings.EggHatch ??= new EggHatchSettings();
        private HatchStepSettings StepSettings => Egg.Steps ??= new HatchStepSettings();
        private bool IsRunningSteps => _runCancellation is not null;

        private void InitializeStepTab()
        {
            Egg.Normalize();
            _inspectTimer.Tick += (_, _) => InspectLatestFrame();
            RefreshStepList();
            StepListBox.SelectedIndex = 0;
        }

        private GameState? SelectedStep => (StepListBox.SelectedItem as ListBoxItem)?.Tag is GameState state ? state : null;

        private void RefreshStepList()
        {
            int selected = StepListBox.SelectedIndex;
            StepListBox.Items.Clear();
            for (int i = 0; i < HatchStateMachine.FlowStates.Count; i++)
            {
                GameState state = HatchStateMachine.FlowStates[i];
                bool running = _runningStep == state;
                StepListBox.Items.Add(new ListBoxItem
                {
                    Tag = state,
                    Content = $"{(running ? "▶ " : "")}{i + 1}. {HatchStepRunner.DisplayName(state)}",
                    FontWeight = running ? FontWeights.Bold : FontWeights.Normal,
                    Background = running ? CurrentBrush : Brushes.Transparent,
                    Padding = new Thickness(4, 3, 4, 3)
                });
            }

            StepListBox.SelectedIndex = selected;
        }

        private void StepListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SelectedStep is { } step)
            {
                BuildStepSettings(step);
            }
        }

        // ------------------------------------------------------------------
        // 工程ごとの設定
        // ------------------------------------------------------------------

        private void BuildStepSettings(GameState step)
        {
            StepTitleText.Text = HatchStepRunner.DisplayName(step);
            StepDescriptionText.Text = DescribeStep(step);
            SettingsMessageText.Text = "";
            StepSettingsGrid.Children.Clear();
            StepSettingsGrid.RowDefinitions.Clear();
            HatchStepSettings s = StepSettings;

            switch (step)
            {
                case GameState.FlyToTown:
                    AddText("そらをとぶで向かう町", () => s.TownName, v => s.TownName = v.Trim(),
                        "キャラクター移動に同じ名前の目的地があればその登録で、無ければ地図画像の町の名前で向かいます。空欄ならこの工程は何もしません");
                    AddBool("もう町か近くのエリアにいれば移動しない", () => s.SkipFlyIfNearTown, v => s.SkipFlyIfNearTown = v);
                    AddText("ほかに近くとみなすエリア（、区切り）", () => s.NearTownAreas, v => s.NearTownAreas = v.Trim(),
                        "町のあるエリア（ベイクタウンなら南6番エリア）は書かなくても近くとみなします。例: 南4番エリア");
                    AddInt("町からこの距離以内なら近くとみなす（地図画像の px）", () => s.NearTownRadius, v => s.NearTownRadius = v, 0, 500,
                        "エリアの境目の近くでエリアの判定が外れても、町の近くなら移動しません。ログに町までの距離が出ます");
                    break;

                case GameState.GatherParents:
                    AddHeader("親（孵化メニューと同じ設定）");
                    AddParent("親1", Egg.Parent1, () => s.Parent1IconPng, png => s.Parent1IconPng = png);
                    AddParent("親2", Egg.Parent2, () => s.Parent2IconPng, png => s.Parent2IconPng = png);
                    AddHeader("手持ちに入れる位置");
                    AddInt("親1を入れる手持ち（1〜6）", () => s.Parent1PartySlot, v => s.Parent1PartySlot = v, 1, 6,
                        "そこにいたポケモンは、親1がいたボックスのマスへ入れかわります。親1・親2の位置以外の手持ちは、最後に全部ボックスへ預けます");
                    AddInt("親2を入れる手持ち（1〜6）", () => s.Parent2PartySlot, v => s.Parent2PartySlot = v, 1, 6);
                    AddBool("指定のボックスに居なければ全部のボックスを探す", () => s.SearchAllBoxes, v => s.SearchAllBoxes = v);
                    AddBool("国際孵化になる組み合わせ（言語の違う親）を選ぶ", () => s.PreferInternational, v => s.PreferInternational = v);
                    AddBool("親を入れる前に、手持ち1以外を親のボックス以外へ預ける", () => s.DepositBeforeGather, v => s.DepositBeforeGather = v,
                        "親・孵化用のポケモンのボックスが満杯でも、手持ちのポケモンが親のマスをふさがず、親を戻す場所が残ります");
                    AddBool("終わったら、孵化を始める前の手持ちに戻す", () => s.RestorePartyAtEnd, v => s.RestorePartyAtEnd = v,
                        "最初の回で親を手持ちに加える前の手持ちを覚え、預けたマスを追いかけて、タマゴが無くなって終わる時に同じ並びへ戻します。色違い・エラー・End で止めた時は戻しません");
                    AddBool("手持ちに加えた後、空のボックスを開いてから閉じる", () => s.MoveToEmptyBoxAfterGather, v => s.MoveToEmptyBoxAfterGather = v,
                        "受け取ったタマゴは最後に開いていたボックスの空きに入るので、タマゴと孵ったポケモンが空のボックスにまとまります。空のボックスが無ければ今のボックスのままです");
                    AddBoxCommon();
                    break;

                case GameState.GetEggPower:
                    AddBool("食事をして孵化パワーをつける", () => s.UseEggPower, v => s.UseEggPower = v,
                        "オフなら食事をせずにタマゴを集めます。自動操作の画面の「孵化パワー」と同じ設定です");
                    AddChoice("食事をしない時に、ピクニックの場所まで歩くルート", RouteChoices(), () => s.NoPowerRoute, v => s.NoPowerRoute = v,
                        "ポケモンセンターの前からのルート。「（歩かない）」なら、いつものルートでレストランに入り、注文せずにメニューを閉じてから、食事の後のルートを歩きます");
                    AddChoice("レストランの店員の前まで歩くルート", RouteChoices(), () => s.RestaurantRoute, v => s.RestaurantRoute = v,
                        "キャラクター移動で記録したルート。ポケモンセンターの前から店のドアに入るところまでで足ります（入ると店員の会話が始まります）。そらをとぶで着いた直後でなければ、先に町へそらをとぶで戻ってから歩きます。「（歩かない）」なら今の場所で A を押します");
                    AddInt("メニューが出なければ歩き直す最大の回数", () => s.RestaurantRouteAttempts, v => s.RestaurantRouteAttempts = v, 1, 10,
                        "歩いている人にぶつかって止まったときなど、そらをとぶからルートを歩き直します（最初の 1 回を含む）");
                    AddText("注文する料理の名前", () => s.DishName, v => s.DishName = v.Trim(),
                        "メニューの右のページの料理名を読んで選びます（ベイクタウンのレストランならフィスのコンポートでタマゴパワー Lv.2）。空欄なら下の位置で選びます");
                    AddInt("料理名が空欄のときの位置（上から何番目）", () => s.DishIndex + 1, v => s.DishIndex = v - 1, 1, 5);
                    AddBool("食事の画面でタマゴパワーを確かめる（出なければ止める）", () => s.CheckEggPower, v => s.CheckEggPower = v);
                    AddInt("メニューが出るまで A を押す最大（秒）", () => s.RestaurantMenuTimeoutSeconds, v => s.RestaurantMenuTimeoutSeconds = v, 3, 120);
                    AddInt("食事の会話を A で送る最大（秒）", () => s.EatingSeconds, v => s.EatingSeconds = v, 0, 300,
                        "「またのご来店を…」の会話が出たら、この時間より前でも終わります");
                    AddChoice("食事の後にレストランと町を出るルート", RouteChoices(), () => s.AfterMealRoute, v => s.AfterMealRoute = v,
                        "キャラクター移動で記録したルート。ピクニックは町の中ではできないので、町の外まで歩くルートを選んでください");
                    break;

                case GameState.StartPicnic:
                    AddInt("メニューの「ピクニック」（上から何番目）", () => s.MenuPicnicIndex + 1, v => s.MenuPicnicIndex = v - 1, 1, 6);
                    AddInt("ピクニック画面になるまで待つ最大（秒）", () => s.PicnicStartTimeoutSeconds, v => s.PicnicStartTimeoutSeconds = v, 3, 120);
                    AddInt("ボタンを押した後の待ち（ミリ秒）", () => s.ButtonWaitMilliseconds, v => s.ButtonWaitMilliseconds = v, 50, 5000);
                    break;

                case GameState.WaitEggGeneration:
                    AddDouble("バスケットを確かめる間隔（分）", () => s.EggWaitMinutes, v => s.EggWaitMinutes = v, 0.1, 120);
                    AddDouble("タマゴパワーが続く時間（分）", () => s.EggPowerMinutes, v => s.EggPowerMinutes = v, 0, 120,
                        "食事をしてからこの時間が過ぎるまで、バスケットを確かめ続けます（この工程だけ実行したときは、始めた時から数えます）");
                    AddInt("食事をしない時に集めるタマゴの数", () => s.NoPowerEggTarget, v => s.NoPowerEggTarget = v, 1, 300,
                        "この数が集まるまでピクニックを続けてから、孵化へ進みます");
                    AddDouble("食事をしない時にバスケットを確かめる間隔（分）", () => s.NoPowerWaitMinutes, v => s.NoPowerWaitMinutes = v, 0.1, 120);
                    AddDouble("食事をしない時、タマゴが増えなければやめる時間（分）", () => s.NoPowerStallMinutes, v => s.NoPowerStallMinutes = v, 5, 600,
                        "この時間 1 個も増えなければ、集まった分の孵化へ進みます。1 個も無ければ、止めて知らせます");
                    AddChoice("バスケットの前へ歩くルート", RouteChoices(), () => s.BasketRoute, v => s.BasketRoute = v,
                        "キャラクター移動で記録したルート。ピクニックを始めた位置からテーブルを回り込み、横の黄色い台のバスケットの前まで歩くものを選んでください。同じピクニックの 2 回目からは歩きません。「（歩かない）」ならその場で A を押します");
                    AddInt("バスケットで A を押す最大の回数", () => s.BasketAPresses, v => s.BasketAPresses = v, 1, 200,
                        "タマゴを受け取ったら、空の表示が出るまでバスケットを確かめ直します");
                    AddInt("バスケットが開いたか見る A の回数", () => s.BasketOpenChecks, v => s.BasketOpenChecks = v, 1, 20,
                        "この回数押してもバスケットの会話が出なければ、向きを変えて押し直し、だめならピクニックを開き直して歩き直します");
                    AddInt("向きを変える時にスティックを倒す時間（ミリ秒）", () => s.BasketNudgeMilliseconds, v => s.BasketNudgeMilliseconds = v, 30, 1000);
                    AddInt("続けて空ならお知らせする回数（0 で知らせない）", () => s.EmptyBasketWarnCycles, v => s.EmptyBasketWarnCycles = v, 0, 10,
                        "止めはせず、状態のファイルと通知で知らせます");
                    break;

                case GameState.SetupParty:
                    AddHatcher();
                    AddHeader("孵化用のポケモンが空欄のとき（親をボックスへ戻す）");
                    AddBoxChoice("親を戻すボックス", () => s.ParentReturnBox - 1, v => s.ParentReturnBox = v + 1, "（孵化メニューの親のボックス）");
                    AddInt("親1がいる手持ち（1〜6）", () => s.Parent1PartySlot, v => s.Parent1PartySlot = v, 1, 6);
                    AddInt("親2がいる手持ち（1〜6）", () => s.Parent2PartySlot, v => s.Parent2PartySlot = v, 1, 6);
                    AddBoxCommon();
                    break;

                case GameState.PrepareHatching:
                case GameState.RefillEgg:
                    AddBoxChoice("タマゴが入っているボックス", () => s.EggBox - 1, v => s.EggBox = v + 1, null);
                    AddInt("タマゴを入れる最初の手持ち（1〜6）", () => s.EggFirstPartySlot, v => s.EggFirstPartySlot = v, 1, 6,
                        "1 番目にほのおのからだのポケモンを置くなら 2");
                    AddInt("1 回に手持ちへ入れるタマゴの数", () => s.EggsPerBatch, v => s.EggsPerBatch = v, 1, 5);
                    if (step == GameState.PrepareHatching)
                    {
                        AddHatcher();
                    }

                    AddBoxCommon();
                    break;

                case GameState.Hatching:
                    AddButton("ピクニックを終わるボタン", () => s.PicnicQuitButton, v => s.PicnicQuitButton = v);
                    AddInt("「やめますか」が出るまで待つ（ミリ秒）", () => s.PicnicQuitConfirmWaitMilliseconds, v => s.PicnicQuitConfirmWaitMilliseconds = v, 0, 10000,
                        "ボタンの後に確認が出るので A で終わります。手持ちの整理の前にもピクニックを終わります");
                    AddInt("A の後フィールドに戻るまで待つ（ミリ秒）", () => s.PicnicQuitDoneWaitMilliseconds, v => s.PicnicQuitDoneWaitMilliseconds = v, 0, 30000);
                    AddChoice("ピクニックの場所から走り回る場所へ歩くルート", RouteChoices(), () => s.WalkToHatchRoute, v => s.WalkToHatchRoute = v,
                        "バスケットの前でピクニックを終えたところから、ベイクタウンの大通りなどへ歩くルート。空欄ならそらをとぶで町へ飛んでから下のルートを歩きます。ルートの最後に大通りの画面のチェックポイントを入れておくと、画面が合わなかった時はそらをとぶに切りかえます");
                    AddChoice("歩いた後、町に着いたかの確かめ方", new List<(string Label, string Value)>
                        {
                            ("ピクニックを選ぶ（町の中なら始まらない）", ((int)HatchArrivalCheck.Picnic).ToString()),
                            ("マップの町の色で調べる（町のすぐ外の草地も見分ける）", ((int)HatchArrivalCheck.MapColor).ToString()),
                            ("マップで現在地を調べる", ((int)HatchArrivalCheck.Map).ToString()),
                            ("確かめない", ((int)HatchArrivalCheck.None).ToString())
                        }, () => ((int)s.ArrivalCheck).ToString(), v => s.ArrivalCheck = (HatchArrivalCheck)int.Parse(v),
                        "着いていなければ、そらをとぶで町へ飛んでから下のルートを歩きます。どちらとも分からないときは着いたとみなします");
                    AddDouble("町の色とみなす割合（マップの町の色で調べるとき）", () => s.TownColorThreshold, v => s.TownColorThreshold = v, 0.01, 1,
                        "ログの「マップの主人公のまわりの町の色」を見て決めてください（大通り 0.32、ピクニックの場所 0.07 でした）");
                    AddDouble("着いたとみなす町からの距離（マップで調べるとき・地図画像の px）", () => s.HatchArrivalRadius, v => s.HatchArrivalRadius = v, 0, 1000,
                        "ログの「歩いた後の現在地」の距離を見て決めてください");
                    AddBool("歩くルートがあっても必ずそらをとぶで町へ飛ぶ", () => s.AlwaysFlyBeforeHatch, v => s.AlwaysFlyBeforeHatch = v);
                    AddChoice("そらをとぶの後、走り回る場所へ歩くルート", RouteChoices(), () => s.HatchRoute, v => s.HatchRoute = v,
                        "そらをとぶで着いたポケモンセンターの前から、ベイクタウンの大通りなど走り回る場所まで歩くルート。タマゴの補充の後は歩かず、同じ場所で走ります");
                    AddDouble("孵化を待つ最大（分）", () => s.HatchTimeoutMinutes, v => s.HatchTimeoutMinutes = v, 0.1, 120);
                    AddInt("スティックの入力を送り直す間隔（ミリ秒）", () => s.CircleStepMilliseconds, v => s.CircleStepMilliseconds = v, 30, 2000,
                        "左スティックを前、右スティック（視点）を右に倒し続けて、ほぼ同じ場所で回ります。戦闘になったら「にげる」で逃げます");
                    AddInt("会話を読む間隔（ミリ秒）", () => s.DialogCheckMilliseconds, v => s.DialogCheckMilliseconds = v, 300, 10000);
                    AddInt("手持ちのタマゴの数（この工程だけ実行するとき）", () => s.EggsPerBatch, v => s.EggsPerBatch = v, 1, 5);
                    AddHeader("進まなくなった時");
                    AddInt("関係のない会話がこの回数続いたら戻る", () => s.StuckDialogChecks, v => s.StuckDialogChecks = v, 1, 20,
                        "店員との会話などが開いたままになった時。B で閉じて（注文や購入はしない）、そらをとぶで町へ戻って歩き直します");
                    AddDouble("この時間 1 匹も孵らなければ戻る（分、0 で見ない）", () => s.NoHatchProgressMinutes, v => s.NoHatchProgressMinutes = v, 0, 60);
                    AddInt("1 回の孵化で戻る回数", () => s.MaxStuckRecoveries, v => s.MaxStuckRecoveries = v, 0, 10);
                    AddInt("この回数続けて走ったら町へ戻って歩き直す（0 で戻らない）", () => s.ReturnToHatchSpotEveryBatches, v => s.ReturnToHatchSpotEveryBatches = v, 0, 50,
                        "ぐるぐる走るうちに店の入口などへ寄っていくのを防ぎます。「そらをとぶの後、走り回る場所へ歩くルート」が要ります");
                    AddHeader("止まった時（AUTO）");
                    AddInt("同じ工程をやり直す回数（読み違いなど）", () => s.StepRetryLimit, v => s.StepRetryLimit = v, 0, 10);
                    AddInt("町へ戻ってやり直す回数（1 回の実行で）", () => s.RestartLimit, v => s.RestartLimit = v, 0, 20,
                        "色違い・取り違えのおそれ・設定の誤りなどでは、やり直さずに止めます");
                    break;

                case GameState.CheckShiny:
                    AddInt("色違いマークの範囲 X", () => s.ShinyMarkX, v => s.ShinyMarkX = v, 0, 1279);
                    AddInt("色違いマークの範囲 Y", () => s.ShinyMarkY, v => s.ShinyMarkY = v, 0, 719);
                    AddInt("色違いマークの範囲 幅", () => s.ShinyMarkWidth, v => s.ShinyMarkWidth = v, 1, 1280);
                    AddInt("色違いマークの範囲 高さ", () => s.ShinyMarkHeight, v => s.ShinyMarkHeight = v, 1, 720);
                    AddDouble("色違いとみなす白の割合（しきい値）", () => s.ShinyMarkThreshold, v => s.ShinyMarkThreshold = v, 0.001, 1,
                        "右の「判定する」で、色違いのポケモンを選んだときの値と、通常のときの値を見比べて決めてください");
                    AddBool("色違いでなければ孵化ポケモンのボックスへ移す", () => s.MoveHatchedToBox, v => s.MoveHatchedToBox = v,
                        "オフなら手持ちに残し、タマゴの補充でボックスのタマゴと入れかえます");
                    AddBoxChoice("孵化ポケモンのボックス", () => Egg.Hatch.BoxIndex, v => SetHatchBox(v), "（未選択）");
                    AddBool("色違いでなかった孵化ポケモンを逃がす（元に戻せません）", () => s.ReleaseHatched, v => s.ReleaseHatched = v,
                        "この実行でタマゴを入れた手持ちの欄で孵ったポケモンだけを逃がします。色違い候補・判定に迷うもの・孵化用・元の手持ちは逃がしません");
                    AddDouble("逃がすのは色違いマークの値がしきい値のこの割合より小さい時だけ", () => s.ReleaseMaxShinyRatio, v => s.ReleaseMaxShinyRatio = v, 0.01, 1);
                    AddInt("メニューで「逃がす」まで下を押す回数（目安）", () => s.ReleaseMenuDownPresses, v => s.ReleaseMenuDownPresses = v, 0, 10,
                        "目安です。黄色のカーソルの文字が「逃がす」になったかを画面で確かめてから選びます。合わせられなければ何もせずに止めます");
                    AddInt("「逃がしますか」で「はい」まで上を押す回数（目安）", () => s.ReleaseConfirmUpPresses, v => s.ReleaseConfirmUpPresses = v, 0, 3);
                    AddBool("タマゴが無くなったら最初からやり直す（色違いが出るまで）", () => s.RepeatUntilShiny, v => s.RepeatUntilShiny = v,
                        "オフならボックスのタマゴが無くなったところで終わります");
                    break;
            }
        }

        /// <summary>孵化用のポケモンの設定欄（手持ちの整理と孵化の準備で同じ設定を使う）。</summary>
        private void AddHatcher()
        {
            HatchStepSettings s = StepSettings;
            AddHeader("孵化用のポケモン（孵化メニューと同じ設定。親1と入れかえる）");
            AddPokemonSelection("孵化用のポケモン", Egg.Hatcher, "空欄なら孵化用のポケモンは手持ちに加えず、親をボックスへ戻します");
            AddText("特性（これと一致するものだけ選ぶ）", () => s.HatcherAbility, v => s.HatcherAbility = v.Trim(),
                "ボックスの右の欄の「とくせい」と比べます。ジャッジやポケモンの絵の表示のときは＋でステータスの表示に切りかえてから読みます");
            AddBool("指定のボックスに居なければ全部のボックスを探す", () => s.SearchAllBoxes, v => s.SearchAllBoxes = v);
        }

        private static string DescribeStep(GameState step) => step switch
        {
            GameState.FlyToTown =>
                "マップを開き、全体図でプレイヤーのアイコンを探して現在地のエリアを調べます。町のあるエリア（ベイクタウンなら南6番エリア）か、近くとみなすエリアにいればマップを閉じて次へ進みます。" +
                "違えば町のアイコンにカーソルを合わせて A →「そらをとぶ」→「はい」で移動します。現在地が分からないときも移動します。",
            GameState.GatherParents =>
                "X → メニューの「ボックス」→ 親のボックスへ L/R で切りかえ（ボックス名を文字認識で確認）→ ポケモンのいるマスを順に選び、右上の名前（ニックネームと 2 行目）が親1・親2の名前と一致したら Y でつかんで手持ちの指定の位置と入れかえます。" +
                "親1・親2の位置以外の手持ちは、全部ボックスの空いているマスへ預けます。最後に右上の名前で確かめて、B でボックスを閉じます。",
            GameState.GetEggPower =>
                "ルートが選ばれていれば、町の中を店員の前まで歩きます（町へは最初の工程のそらをとぶで着いています）。A で話しかけ、レストランのメニュー画面になったら、右のページの料理名を読みながら設定の料理（フィスのコンポート）を選びます。" +
                "支払い（おこづかいで払う）と会話を A で送り、食事の画面の右上に「タマゴパワー」が出たことを確かめます。「またのご来店を…」が出たら、ルートが選ばれていればレストランと町を出ます",
            GameState.StartPicnic =>
                "X → メニューの「ピクニック」を黄色いカーソルで選んで A。画面左下の「ピクニックをおわる」が見えたらピクニック開始と判定します。",
            GameState.WaitEggGeneration =>
                "タマゴパワーが続く間（既定 30 分）、間隔（既定 5 分）ごとにバスケットを確かめます。待っている間は 5 秒ごとにピクニック画面のままか確認し、見失ったら止めます。ルートが選ばれていればバスケットの前へ歩き、A でタマゴを受け取ります",
            GameState.SetupParty =>
                "ボックスを開き、名前と特性（ほのおのからだ）が一致する孵化用のポケモンを探して、手持ちの親1と入れかえます（親1は孵化用のポケモンがいたマスへ入ります）。" +
                "続けて残りの手持ち（親2など）を同じボックスの空いているマスへ預けます。孵化用のポケモンが空欄なら、手持ちの親を戻すボックスの空いているマスへ移します。",
            GameState.PrepareHatching =>
                "孵化用のポケモンが手持ちにいるか確かめます（いなければ手持ちの整理と同じく親1と入れかえ、残りを預けます。名前が同じでも特性が違えば選びません）。" +
                "続けてタマゴのボックスへ切りかえ、右上の名前が「タマゴ」のマスを探して、手持ちの 2 番目から順に移します",
            GameState.Hatching =>
                "ピクニック中なら終わってから、左スティックで円を描いて走り回ります。会話の文字を読み、「おや？」なら A、「うまれた」なら孵化として数え、手持ちのタマゴの数だけ孵ったら終わります。",
            GameState.CheckShiny =>
                "ボックスを開き、タマゴを入れた手持ちを順に選んで、右上の名前の右にある色違いのマーク（白いキラキラ）を判定します。色違い候補なら止めます。通常なら孵化ポケモンのボックスへ移します。",
            GameState.RefillEgg =>
                "孵化の準備と同じ操作で、残りのタマゴを手持ちへ移します。タマゴが無ければ「親1・親2を手持ちに加える」からやり直します。",
            _ => ""
        };

        private void AddBoxCommon()
        {
            HatchStepSettings s = StepSettings;
            AddHeader("ボックス操作（共通）");
            AddInt("メニューの「ボックス」（上から何番目）", () => s.MenuBoxIndex + 1, v => s.MenuBoxIndex = v - 1, 1, 6);
            AddButton("ポケモンをつかむボタン", () => s.GrabButton, v => s.GrabButton = v);
            AddButton("つかんだポケモンを置くボタン", () => s.DropButton, v => s.DropButton = v);
            AddInt("カーソルを動かした後の待ち（ミリ秒）", () => s.CursorWaitMilliseconds, v => s.CursorWaitMilliseconds = v, 50, 3000,
                "右上の名前の表示が変わるまでの時間も含みます。名前の読み間違いが多いときは長くしてください");
            AddInt("ボタンを押した後の待ち（ミリ秒）", () => s.ButtonWaitMilliseconds, v => s.ButtonWaitMilliseconds = v, 50, 5000);
        }

        private void AddParent(string label, PokemonBoxSelection selection, Func<byte[]> getIcon, Action<byte[]> setIcon)
        {
            AddPokemonSelection(label, selection, null);
            AddChoice($"{label}の国", LanguageChoices(), () => ((int)selection.Language).ToString(), value =>
            {
                selection.Language = (NameLanguage)int.Parse(value);
                _eggSettingsChanged?.Invoke();
            }, "右上の名前の文字で見分けます（英語のタマゲタケなら Foongus と出るので「欧米(英語など)」）。指定なしなら、国際孵化になるよう国の違う 2 匹を優先します");
            AddIcon($"{label}の見本のアイコン（任意）", getIcon, setIcon);
        }

        /// <summary>ポケモン名とボックスの欄（孵化メニューの設定と同じものを編集する）。</summary>
        private void AddPokemonSelection(string label, PokemonBoxSelection selection, string? emptyNote)
        {
            AddText($"{label}のポケモン名", () => selection.PokemonName, text =>
            {
                text = text.Trim();
                PokemonEntry? entry = string.IsNullOrEmpty(text) ? null : PokemonDatabase.Find(text, PokemonDatabase.All);
                selection.PokemonName = entry?.Name ?? text;
                selection.DexNo = entry?.DexNo ?? 0;
                SettingsMessageText.Text = entry is null && text.Length > 0
                    ? $"「{text}」は図鑑に見つかりません（ニックネームならこのまま名前で探します）"
                    : "";
                _eggSettingsChanged?.Invoke();
            }, "ボックスの右上に出る名前（ニックネームか 2 行目のポケモン名）と比べます" + (emptyNote is null ? "" : "。" + emptyNote));
            AddBoxChoice($"{label}のボックス", () => selection.BoxIndex, index =>
            {
                selection.BoxIndex = index;
                selection.BoxName = index >= 0 && index < Egg.BoxNames.Count ? Egg.BoxNames[index] : string.Empty;
                _eggSettingsChanged?.Invoke();
            }, "（未選択：全部のボックスを探す）");
        }

        /// <summary>見本のアイコン（ゲーム画面のボックスのマスを切り出した画像）を選ぶ欄。</summary>
        private void AddIcon(string label, Func<byte[]> get, Action<byte[]> set)
        {
            var preview = new System.Windows.Controls.Image { Width = 40, Height = 40, Margin = new Thickness(0, 0, 6, 0), Stretch = Stretch.Uniform };
            var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.Gray, Margin = new Thickness(6, 0, 0, 0) };
            void Refresh()
            {
                byte[] png = get();
                preview.Source = null;
                status.Text = png.Length == 0 ? "なし（名前だけで探します）" : "";
                if (png.Length == 0)
                {
                    return;
                }

                try
                {
                    var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = new MemoryStream(png);
                    bitmap.EndInit();
                    bitmap.Freeze();
                    preview.Source = bitmap;
                }
                catch (Exception exception) when (exception is NotSupportedException or IOException)
                {
                    status.Text = "画像を表示できません";
                }
            }

            var load = new Button { Content = "画像ファイルから…" };
            load.Click += (_, _) =>
            {
                var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "画像|*.png;*.jpg;*.jpeg;*.bmp" };
                if (dialog.ShowDialog(this) != true)
                {
                    return;
                }

                using Mat image = Cv2.ImRead(dialog.FileName, ImreadModes.Unchanged);
                using IconFeature? feature = image.Empty() ? null : BoxScreenVision.ExtractIcon(image);
                if (feature is null)
                {
                    SettingsMessageText.Text = "この画像からポケモンの絵を取り出せませんでした。ボックスのマス 1 つ分を切り出した画像を選んでください。";
                    return;
                }

                set(image.ImEncode(".png"));
                SettingsMessageText.Text = "";
                AddLog($"{label}を {Path.GetFileName(dialog.FileName)} にしました。");
                Refresh();
            };
            var clear = new Button { Content = "消す" };
            clear.Click += (_, _) =>
            {
                set(Array.Empty<byte>());
                Refresh();
            };

            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(preview);
            panel.Children.Add(load);
            panel.Children.Add(clear);
            panel.Children.Add(status);
            Refresh();
            AddRow(label, panel,
                "ゲーム画面のボックスのマス 1 つ分を切り出した画像（カーソルの当たっていないマス）。" +
                "あると、似ているマスから先に名前を確かめるので早く見つかります。無くても全部のマスを名前で確かめます");
        }

        private void SetHatchBox(int index)
        {
            Egg.Hatch.BoxIndex = index;
            Egg.Hatch.BoxName = index >= 0 && index < Egg.BoxNames.Count ? Egg.BoxNames[index] : string.Empty;
            _eggSettingsChanged?.Invoke();
        }

        public static List<(string Label, string Value)> LanguageChoices() => new()
        {
            ("指定なし", ((int)NameLanguage.Unknown).ToString()),
            ("日本", ((int)NameLanguage.Japanese).ToString()),
            ("欧米(英語など)", ((int)NameLanguage.Latin).ToString()),
            ("韓国", ((int)NameLanguage.Korean).ToString()),
            ("中国・台湾", ((int)NameLanguage.Chinese).ToString())
        };

        private List<(string Label, string Value)> RouteChoices()
        {
            var choices = new List<(string, string)> { ("（歩かない）", string.Empty) };
            choices.AddRange(Settings.Navigation.Routes.Select(route => (route.Name, route.Name)));
            return choices;
        }

        private int AddRow(string label, FrameworkElement editor, string? toolTip)
        {
            int row = StepSettingsGrid.RowDefinitions.Count;
            StepSettingsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 8, 3), ToolTip = toolTip };
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 0);
            editor.Margin = new Thickness(0, 3, 0, 3);
            editor.ToolTip = toolTip;
            Grid.SetRow(editor, row);
            Grid.SetColumn(editor, 1);
            StepSettingsGrid.Children.Add(text);
            StepSettingsGrid.Children.Add(editor);
            return row;
        }

        private void AddHeader(string text)
        {
            int row = StepSettingsGrid.RowDefinitions.Count;
            StepSettingsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var header = new TextBlock { Text = text, FontWeight = FontWeights.Bold, Margin = new Thickness(0, row == 0 ? 0 : 10, 0, 2) };
            Grid.SetRow(header, row);
            Grid.SetColumnSpan(header, 2);
            StepSettingsGrid.Children.Add(header);
        }

        private void AddText(string label, Func<string> get, Action<string> set, string? toolTip = null)
        {
            var box = new TextBox { Text = get(), MinWidth = 160, HorizontalAlignment = HorizontalAlignment.Left };
            box.LostFocus += (_, _) =>
            {
                if (box.Text != get())
                {
                    set(box.Text);
                    box.Text = get();
                }
            };
            AddRow(label, box, toolTip);
        }

        private void AddInt(string label, Func<int> get, Action<int> set, int min, int max, string? toolTip = null) =>
            AddNumber(label, get().ToString(CultureInfo.InvariantCulture), text =>
            {
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= min && value <= max)
                {
                    set(value);
                    return true;
                }

                return false;
            }, $"{min}〜{max} の整数", toolTip);

        private void AddDouble(string label, Func<double> get, Action<double> set, double min, double max, string? toolTip = null) =>
            AddNumber(label, get().ToString("0.###", CultureInfo.InvariantCulture), text =>
            {
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value >= min && value <= max)
                {
                    set(value);
                    return true;
                }

                return false;
            }, $"{min.ToString(CultureInfo.InvariantCulture)}〜{max.ToString(CultureInfo.InvariantCulture)} の数", toolTip);

        private void AddNumber(string label, string initial, Func<string, bool> tryApply, string rangeText, string? toolTip)
        {
            var box = new TextBox { Text = initial, Width = 80, HorizontalAlignment = HorizontalAlignment.Left };
            Brush normalBorder = box.BorderBrush;
            box.TextChanged += (_, _) =>
            {
                bool ok = tryApply(box.Text.Trim());
                box.BorderBrush = ok ? normalBorder : InvalidBrush;
                SettingsMessageText.Text = ok ? "" : $"「{label}」は {rangeText} を入れてください（直すまで前の値を使います）";
            };
            AddRow(label, box, toolTip);
        }

        private void AddBool(string label, Func<bool> get, Action<bool> set, string? toolTip = null)
        {
            var check = new CheckBox { IsChecked = get(), VerticalAlignment = VerticalAlignment.Center };
            // Click だけだと、キーボードや UI Automation で切りかえた時に設定へ入らないので、チェックの変化を見る。
            check.Checked += (_, _) => set(true);
            check.Unchecked += (_, _) => set(false);
            // AUTO の画面など、ほかの画面で同じ設定を変えた時に、この画面に戻ったら見せ直す。
            EventHandler refresh = (_, _) =>
            {
                bool value = get();
                if (check.IsChecked != value)
                {
                    check.IsChecked = value;
                }
            };
            check.Loaded += (_, _) => Activated += refresh;
            check.Unloaded += (_, _) => Activated -= refresh;
            AddRow(label, check, toolTip);
        }

        private void AddButton(string label, Func<SwitchButton> get, Action<SwitchButton> set, string? toolTip = null)
        {
            var combo = new ComboBox { Width = 120, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (SwitchButton button in SelectableButtons)
            {
                combo.Items.Add(new ComboBoxItem { Content = button.ToDisplayName(), Tag = button });
            }

            combo.SelectedIndex = Array.IndexOf(SelectableButtons, get());
            combo.SelectionChanged += (_, _) =>
            {
                if ((combo.SelectedItem as ComboBoxItem)?.Tag is SwitchButton button)
                {
                    set(button);
                }
            };
            AddRow(label, combo, toolTip);
        }

        private void AddChoice(string label, List<(string Label, string Value)> choices, Func<string> get, Action<string> set, string? toolTip = null)
        {
            var combo = new ComboBox { MinWidth = 200, HorizontalAlignment = HorizontalAlignment.Left };
            foreach ((string text, string value) in choices)
            {
                combo.Items.Add(new ComboBoxItem { Content = text, Tag = value });
            }

            string current = get();
            int index = choices.FindIndex(choice => choice.Value == current);
            if (index < 0 && !string.IsNullOrEmpty(current))
            {
                // 消えた目的地・ルートの名前でも、設定は残しておく。
                combo.Items.Add(new ComboBoxItem { Content = $"{current}（見つかりません）", Tag = current });
                index = combo.Items.Count - 1;
            }

            combo.SelectedIndex = Math.Max(0, index);
            combo.SelectionChanged += (_, _) =>
            {
                if ((combo.SelectedItem as ComboBoxItem)?.Tag is string value)
                {
                    set(value);
                }
            };
            AddRow(label, combo, toolTip);
        }

        /// <summary>ボックス名から選ぶ。noneLabel を渡すと先頭に「選ばない（-1）」を入れる。</summary>
        private void AddBoxChoice(string label, Func<int> get, Action<int> set, string? noneLabel, string? toolTip = null)
        {
            var combo = new ComboBox { MinWidth = 200, HorizontalAlignment = HorizontalAlignment.Left };
            if (noneLabel is not null)
            {
                combo.Items.Add(new ComboBoxItem { Content = noneLabel, Tag = -1 });
            }

            for (int i = 0; i < Egg.BoxNames.Count; i++)
            {
                combo.Items.Add(new ComboBoxItem { Content = $"{i + 1}: {Egg.BoxNames[i]}", Tag = i });
            }

            int current = get();
            combo.SelectedIndex = noneLabel is not null
                ? (current >= 0 && current < Egg.BoxNames.Count ? current + 1 : 0)
                : Math.Clamp(current, 0, Math.Max(0, Egg.BoxNames.Count - 1));
            combo.SelectionChanged += (_, _) =>
            {
                if ((combo.SelectedItem as ComboBoxItem)?.Tag is int index)
                {
                    set(index);
                }
            };
            AddRow(label, combo, toolTip);
        }

        private void EditBoxNamesButton_Click(object sender, RoutedEventArgs e) => EditBoxNames(Egg.BoxNames);

        private void EditBoxNames(IEnumerable<string> initialNames)
        {
            Keyboard.ClearFocus();
            var editor = new BoxNameEditorWindow(initialNames) { Owner = this };
            if (editor.ShowDialog() != true)
            {
                return;
            }

            // 選んでいるボックスは位置（何番目か）で引き継ぎ、一覧より後ろになったものは未選択に戻す。
            Egg.BoxNames = editor.BoxNames;
            foreach (PokemonBoxSelection selection in new[] { Egg.Parent1, Egg.Parent2, Egg.Hatch })
            {
                if (selection.BoxIndex >= Egg.BoxNames.Count)
                {
                    selection.BoxIndex = -1;
                }

                selection.BoxName = selection.BoxIndex >= 0 ? Egg.BoxNames[selection.BoxIndex] : string.Empty;
            }

            HatchStepSettings s = StepSettings;
            s.EggBox = Math.Min(s.EggBox, Egg.BoxNames.Count);
            if (s.ParentReturnBox > Egg.BoxNames.Count)
            {
                s.ParentReturnBox = 0;
            }

            AddLog($"ボックス名の一覧を変えました（{Egg.BoxNames.Count} 個）。");
            _eggSettingsChanged?.Invoke();
            if (SelectedStep is { } step)
            {
                BuildStepSettings(step);
            }
        }

        private void SaveStepSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            // 入力中のテキストを確定させる。
            Keyboard.ClearFocus();
            Egg.Normalize();
            string filePath = string.IsNullOrWhiteSpace(_mainWindow.ProjectFilePath)
                ? ProjectStore.CreateDefaultFilePath(string.IsNullOrWhiteSpace(Settings.ProjectName) ? Settings.GameTitle : Settings.ProjectName)
                : _mainWindow.ProjectFilePath;
            try
            {
                ProjectStore.Save(Settings, filePath);
                _mainWindow.ProjectFilePath = filePath;
                ProjectStore.AddRecentProject(filePath, Settings);
                SettingsMessageText.Text = "";
                AddLog($"工程の設定をプロジェクトに保存しました: {Path.GetFileName(filePath)}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AddLog($"工程の設定を保存できませんでした: {exception.Message}");
                MessageBox.Show(this, exception.Message, "保存エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            if (SelectedStep is { } step)
            {
                BuildStepSettings(step);
            }
        }

        // ------------------------------------------------------------------
        // 判定だけ
        // ------------------------------------------------------------------

        private void InspectButton_Click(object sender, RoutedEventArgs e) => InspectLatestFrame(force: true);

        private void AutoInspectCheck_Click(object sender, RoutedEventArgs e)
        {
            if (AutoInspectCheck.IsChecked == true)
            {
                _inspectTimer.Start();
                InspectLatestFrame(force: true);
            }
            else
            {
                _inspectTimer.Stop();
            }
        }

        private void InspectLatestFrame(bool force = false)
        {
            if (_inspecting || _closed)
            {
                return;
            }

            if (!_mainWindow.IsCapturing)
            {
                InspectText.Text = "映像がありません。ゲーム操作画面の「Capture board」でキャプチャボードに接続してください。";
                return;
            }

            if (force)
            {
                _inspectFrameNumber = 0;
            }

            if (!_mainWindow.TryCopyLatestFrame(ref _inspectFrameNumber, out Mat? frame) || frame is null)
            {
                return;
            }

            EnsureAnalyzer();
            IVisionAnalyzer? analyzer = _analyzer;
            EggHatchSettings egg = Egg;
            _inspecting = true;
            Task.Run(() =>
            {
                using (frame)
                {
                    return HatchStepRunner.Inspect(frame, analyzer, WindowsOcrLabelReader.Shared, egg);
                }
            }).ContinueWith(task =>
            {
                _inspecting = false;
                if (_closed)
                {
                    return;
                }

                InspectText.Text = task.IsFaulted
                    ? $"判定エラー: {task.Exception?.GetBaseException().Message}"
                    : $"{task.Result}\n{DateTime.Now:HH:mm:ss}";
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        // ------------------------------------------------------------------
        // 実行
        // ------------------------------------------------------------------

        private void RunStepButton_Click(object sender, RoutedEventArgs e) => StartSteps(continueToEnd: false);

        private void RunFromButton_Click(object sender, RoutedEventArgs e) => StartSteps(continueToEnd: true);

        private void StopRunButton_Click(object sender, RoutedEventArgs e)
        {
            _runCancellation?.Cancel();
            _pendingConfirm?.TrySetCanceled();
        }

        private void SendOperationButton_Click(object sender, RoutedEventArgs e) => _pendingConfirm?.TrySetResult(true);

        private void SkipOperationButton_Click(object sender, RoutedEventArgs e) => _pendingConfirm?.TrySetResult(false);

        private void StartSteps(bool continueToEnd)
        {
            if (IsRunningSteps || SelectedStep is not { } start)
            {
                return;
            }

            if (!TryCreateRunner(out HatchStepRunner? runner, out TemplateVisionAnalyzer? analyzer, out SwitchController? controller))
            {
                return;
            }

            var cancellation = new CancellationTokenSource();
            _runCancellation = cancellation;
            SetStepRunButtons(running: true);
            RunStatusText.Text = "";
            AddLog(continueToEnd ? $"「{HatchStepRunner.DisplayName(start)}」から続けて実行します。" : $"「{HatchStepRunner.DisplayName(start)}」を実行します。");

            Task.Run(() =>
            {
                GameState state = start;
                NavigationRunner.RunWithAutomaticMode(controller, () =>
                {
                    while (true)
                    {
                        GameState current = state;
                        Dispatcher.BeginInvoke(() => SetRunningStep(current));
                        state = runner.Run(current, cancellation.Token);
                        if (!continueToEnd || state == GameState.Completed)
                        {
                            break;
                        }
                    }
                });
                return state;
            }).ContinueWith(task =>
            {
                analyzer?.Dispose();
                _runCancellation = null;
                cancellation.Dispose();
                ClearPendingOperation();
                SetRunningStep(null);
                if (_closed)
                {
                    return;
                }

                SetStepRunButtons(running: false);
                Exception? failure = task.Exception?.GetBaseException();
                string message = failure switch
                {
                    null when task.Result == GameState.Completed => "完了しました。",
                    null => $"終わりました。次の工程は「{HatchStepRunner.DisplayName(task.Result)}」です。",
                    _ => DescribeFailure(failure)
                };
                ShowRunResult(message, failure);
                if (failure is null && task.Result != GameState.Completed)
                {
                    SelectStep(task.Result);
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private static string DescribeFailure(Exception failure) => failure switch
        {
            OperationCanceledException => "停止しました。",
            ShinyFoundException => $"色違い候補で止めました: {failure.Message}",
            HatchStepException or NavigationException => $"止めました: {failure.Message}",
            _ => $"エラーで止めました: {failure.Message}"
        };

        private void ShowRunResult(string message, Exception? failure)
        {
            RunStatusText.Text = message;
            RunStatusText.Foreground = failure is null or OperationCanceledException ? Brushes.Black : InvalidBrush;
            AddLog(message);
        }

        /// <summary>「画面から読み込む」: 今表示しているボックスから R で 1 つずつ切りかえながら 32 個のボックス名を読み、その順で一覧にする。</summary>
        private void ReadBoxNamesButton_Click(object sender, RoutedEventArgs e)
        {
            if (IsRunningSteps)
            {
                return;
            }

            const int count = EggHatchSettings.DefaultBoxCount;
            if (MessageBox.Show(this,
                    $"今ゲームで表示しているボックスから順に、R で切りかえながら {count} 個のボックス名を読み込みます。\n" +
                    "最初に表示しているボックスが一覧の 1 番目（ボックス1）になります。\n\n" +
                    "1 番目にしたいボックスをゲームで表示してから OK を押してください。",
                    "ボックス名を画面から読み込む", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK)
            {
                return;
            }

            if (!TryCreateRunner(out HatchStepRunner? runner, out TemplateVisionAnalyzer? analyzer, out SwitchController? controller))
            {
                return;
            }

            List<string> known = Egg.BoxNames.ToList();
            var cancellation = new CancellationTokenSource();
            _runCancellation = cancellation;
            SetStepRunButtons(running: true);
            RunStatusText.Text = "";
            AddLog("ボックス名を画面から読み込みます。");
            Task.Run(() =>
            {
                List<string> names = new();
                NavigationRunner.RunWithAutomaticMode(controller, () => names = runner.ReadAllBoxNames(known, count, cancellation.Token));
                return names;
            }).ContinueWith(task =>
            {
                analyzer?.Dispose();
                _runCancellation = null;
                cancellation.Dispose();
                ClearPendingOperation();
                if (_closed)
                {
                    return;
                }

                SetStepRunButtons(running: false);
                Exception? failure = task.Exception?.GetBaseException();
                if (failure is not null)
                {
                    ShowRunResult(DescribeFailure(failure), failure);
                    return;
                }

                ShowRunResult($"ボックス名を {task.Result.Count} 個読みました。読み違いがあれば直して OK を押してください。", null);
                EditBoxNames(task.Result);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// <summary>
        /// 操作を送れるか確かめて、工程を実行するクラスを作る。送れないときはメッセージを出して false。
        /// </summary>
        private bool TryCreateRunner(
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out HatchStepRunner? runner,
            out TemplateVisionAnalyzer? analyzer,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SwitchController? controller)
        {
            runner = null;
            analyzer = null;
            controller = null;
            if (_loopTimer.IsEnabled && IsAutoMode)
            {
                ShowStepMessage("「状態遷移」タブの通常実行を止めてから使ってください。");
                return false;
            }

            if (!CanSendCommands(out string reason))
            {
                ShowStepMessage(reason);
                return false;
            }

            if (!_mainWindow.IsCapturing)
            {
                ShowStepMessage("映像がありません。ゲーム操作画面の「Capture board」でキャプチャボードに接続してください。");
                return false;
            }

            if (_controllerAccessor() is not SwitchController connected)
            {
                return false;
            }

            controller = connected;
            Keyboard.ClearFocus();
            Egg.Normalize();
            analyzer = TemplateVisionAnalyzer.TryLoadDefault(out string? error);
            if (analyzer is null)
            {
                AddLog($"画面判定テンプレートを読み込めませんでした（{error}）。画面の判定が要る工程は止まります。");
            }

            runner = new HatchStepRunner(
                connected,
                _mainWindow.TryCopyLatestFrame,
                analyzer,
                WindowsOcrLabelReader.Shared,
                Settings,
                _mainWindow.ControllerProfile,
                message => Dispatcher.BeginInvoke(() => AddLog(message)),
                ConfirmOperation);
            return true;
        }

        /// <summary>工程の実行スレッドから呼ばれる。「1操作ずつ確認」がオンなら、送る・送らないが押されるまで待つ。</summary>
        private bool ConfirmOperation(string description, CancellationToken cancellationToken)
        {
            bool confirmEach = Dispatcher.Invoke(() => ConfirmEachCheck.IsChecked == true);
            if (!confirmEach)
            {
                Dispatcher.BeginInvoke(() => PendingOperationText.Text = description);
                return true;
            }

            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.Invoke(() =>
            {
                _pendingConfirm = pending;
                PendingOperationText.Text = description;
                SendOperationButton.IsEnabled = true;
                SkipOperationButton.IsEnabled = true;
            });

            try
            {
                using (cancellationToken.Register(() => pending.TrySetCanceled()))
                {
                    return pending.Task.GetAwaiter().GetResult();
                }
            }
            catch (TaskCanceledException)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            finally
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(_pendingConfirm, pending))
                    {
                        ClearPendingOperation();
                    }
                });
            }
        }

        private void ClearPendingOperation()
        {
            _pendingConfirm = null;
            PendingOperationText.Text = "（なし）";
            SendOperationButton.IsEnabled = false;
            SkipOperationButton.IsEnabled = false;
        }

        private void SetRunningStep(GameState? step)
        {
            _runningStep = step;
            if (!_closed)
            {
                RefreshStepList();
            }
        }

        private void SelectStep(GameState step)
        {
            foreach (object item in StepListBox.Items)
            {
                if (item is ListBoxItem { Tag: GameState state } && state == step)
                {
                    StepListBox.SelectedItem = item;
                    return;
                }
            }
        }

        private void SetStepRunButtons(bool running)
        {
            RunStepButton.IsEnabled = !running;
            RunFromButton.IsEnabled = !running;
            StopRunButton.IsEnabled = running;
        }

        private void ShowStepMessage(string message)
        {
            RunStatusText.Text = message;
            RunStatusText.Foreground = InvalidBrush;
            AddLog(message);
        }

        private void CloseStepTab()
        {
            _inspectTimer.Stop();
            _runCancellation?.Cancel();
            _pendingConfirm?.TrySetCanceled();
        }
    }
}
