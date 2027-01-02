using AutoGameApprication.Controller;

namespace AutoGameApprication.EggHatching
{
    /// <summary>
    /// 自動孵化の各工程で使う設定（Debug の「孵化ステップ実行」画面で入力し、プロジェクトに保存する）。
    /// 親・孵化ポケモンとボックスは EggHatchSettings（孵化メニュー）の値を使う。
    /// 手持ちの位置・ボックスの位置は画面の表示どおり 1 始まりで持つ。
    /// </summary>
    public sealed class HatchStepSettings
    {
        // ---- 共通 ----

        /// <summary>メインメニュー（X）での「ボックス」の位置（上から 0 始まり）。</summary>
        public int MenuBoxIndex { get; set; } = 1;

        /// <summary>メインメニュー（X）での「ピクニック」の位置（上から 0 始まり）。</summary>
        public int MenuPicnicIndex { get; set; } = 2;

        /// <summary>ボタンを押した後に待つ時間（ミリ秒）。</summary>
        public int ButtonWaitMilliseconds { get; set; } = 450;

        /// <summary>ボックスでカーソルを 1 マス動かした後に待つ時間（ミリ秒）。右上の名前の表示が変わるまでの時間も含む。</summary>
        public int CursorWaitMilliseconds { get; set; } = 350;

        /// <summary>ポケモンをつかむボタン（ボックスの「いれかえ」）。</summary>
        public SwitchButton GrabButton { get; set; } = SwitchButton.Y;

        /// <summary>つかんだポケモンを置くボタン。</summary>
        public SwitchButton DropButton { get; set; } = SwitchButton.A;

        // ---- 0. 町へ移動する（そらをとぶ） ----

        /// <summary>
        /// そらをとぶで向かう町（既定はレストランのあるベイクタウン）。キャラクター移動に同じ名前の目的地があればその登録を、
        /// 無ければ地図画像の町の名前で向かう。空欄ならこの工程は何もしない。
        /// </summary>
        public string TownName { get; set; } = "ベイクタウン";

        /// <summary>もう町のあるエリア（ベイクタウンなら南6番エリア）にいれば、そらをとぶを飛ばす。</summary>
        public bool SkipFlyIfNearTown { get; set; } = true;

        /// <summary>町のあるエリアのほかに「近く」とみなすエリア（読点・カンマ区切り。例: 南4番エリア）。</summary>
        public string NearTownAreas { get; set; } = string.Empty;

        /// <summary>現在地から町（ポケモンセンター）までがこの距離（地図画像の px）以内なら、エリアが違っても近くとみなす。</summary>
        public int NearTownRadius { get; set; } = 60;

        // ---- 1. 親1・親2を手持ちに加える ----

        /// <summary>親1を入れる手持ちの位置（1〜6）。そこにいたポケモンはボックスの親1がいたマスへ入れかわる。</summary>
        public int Parent1PartySlot { get; set; } = 1;

        /// <summary>親2を入れる手持ちの位置（1〜6）。</summary>
        public int Parent2PartySlot { get; set; } = 2;

        /// <summary>
        /// 親1の見本のアイコン（ゲーム画面のボックスのマスから切り出した PNG）。あれば似ているマスから先に名前を確かめる。
        /// 無くても全部のマスを名前で確かめるので見つけられる。
        /// </summary>
        public byte[] Parent1IconPng { get; set; } = Array.Empty<byte>();

        /// <summary>親2の見本のアイコン。</summary>
        public byte[] Parent2IconPng { get; set; } = Array.Empty<byte>();

        /// <summary>
        /// 国際孵化（言語の違う親どうし）になる組み合わせを選ぶ。同じ名前の候補が何匹もいるとき、もう一方の親と言語の違う個体を選び、
        /// 同じ言語の 2 匹になったら、探すボックスの中で言語の違う個体と入れかえる。見つからなければ同じ言語のまま続ける。
        /// </summary>
        public bool PreferInternational { get; set; } = true;

        /// <summary>
        /// 親を手持ちに加えた後、ポケモンが 1 匹もいないボックスまで R で切りかえてからボックスを閉じる。
        /// 受け取ったタマゴは最後に開いていたボックスの空きに入るので、タマゴと孵ったポケモンがそのボックスにまとまる。
        /// </summary>
        public bool MoveToEmptyBoxAfterGather { get; set; } = true;

        /// <summary>
        /// 親を手持ちに入れる前に、手持ち1 以外を親・孵化用のポケモンのボックス以外へ預ける。
        /// 親のボックスが満杯でも、親や孵化用のポケモンを戻す場所が残る。
        /// </summary>
        public bool DepositBeforeGather { get; set; } = true;

        /// <summary>
        /// 孵化を始める前（最初の回で親を手持ちに加える前）の手持ちを覚えておき、ボックスのタマゴが無くなって終わる時に同じ並びへ戻す。
        /// 色違い候補やエラーで止まった時と、End で止めた時は戻さない。
        /// </summary>
        public bool RestorePartyAtEnd { get; set; } = true;

        // ---- 止まった時 ----

        /// <summary>読み違いなどで止まった時、画面を閉じて同じ工程をやり直す回数。</summary>
        public int StepRetryLimit { get; set; } = 2;

        /// <summary>道に迷った時などに、そらをとぶで町へ戻ってその回をやり直す回数（1 回の実行で合わせて）。</summary>
        public int RestartLimit { get; set; } = 3;

        /// <summary>走っている間、孵化と関係のない会話がこの回数続けて読めたら、進まなくなったとみなす。</summary>
        public int StuckDialogChecks { get; set; } = 2;

        /// <summary>走っている間、この時間（分）たっても「おや？」も孵化も無ければ、進まなくなったとみなす。0 で見ない。</summary>
        public double NoHatchProgressMinutes { get; set; } = 6;

        /// <summary>走っている間に進まなくなった時、会話を閉じてそらをとぶで町へ戻る回数（1 回の孵化で）。超えたらその回をやり直す。</summary>
        public int MaxStuckRecoveries { get; set; } = 3;

        /// <summary>この回数続けて同じ場所で走ったら、そらをとぶで町へ戻って走る場所へ歩き直す（0 で戻らない。走り回る場所へ歩くルートが要る）。</summary>
        public int ReturnToHatchSpotEveryBatches { get; set; } = 1;

        /// <summary>指定したボックスに親・孵化用のポケモンがいなければ、ほかのボックスも順に探す。</summary>
        public bool SearchAllBoxes { get; set; }

        // ---- 2. 卵パワーを得る（レストラン） ----

        /// <summary>レストランで食事をして、タマゴパワーをつけてからタマゴを集めるか。オフなら食事をしない（お金はかからないが、タマゴはできにくい）。</summary>
        public bool UseEggPower { get; set; } = true;

        /// <summary>
        /// 食事をしない時に、ポケモンセンターの前からピクニックをする場所まで歩くルート。
        /// 空欄なら、いつものルートでレストランに入り、注文せずにメニューを閉じてから、食事の後のルートを歩く。
        /// </summary>
        public string NoPowerRoute { get; set; } = string.Empty;

        /// <summary>食事をしない時に、この数のタマゴが集まるまでピクニックを続ける。</summary>
        public int NoPowerEggTarget { get; set; } = 30;

        /// <summary>食事をしない時に、バスケットを確かめる間隔（分）。</summary>
        public double NoPowerWaitMinutes { get; set; } = 10;

        /// <summary>食事をしない時に、この時間（分）タマゴが 1 個も増えなければ、集めるのをやめる（ずっと待ち続けないため）。</summary>
        public double NoPowerStallMinutes { get; set; } = 60;

        /// <summary>
        /// 町の中でレストランの店員の前まで歩くルート（キャラクター移動で記録したもの）。
        /// 町へは最初の工程のそらをとぶで着いているので、ここでは歩くだけ。空欄なら歩かずに、店員の前に立っている前提で話しかける。
        /// </summary>
        public string RestaurantRoute { get; set; } = string.Empty;

        /// <summary>レストランのメニューが出ないとき（歩いている人にぶつかったなど）、そらをとぶからルートを歩き直す最大の回数（最初の 1 回を含む）。</summary>
        public int RestaurantRouteAttempts { get; set; } = 3;

        /// <summary>
        /// 古いプロジェクトファイルの読み込み用（前はここで目的地へそらをとぶをしていた）。
        /// RestaurantRoute が空なら、この目的地の「着いた後のルート」を歩くルートとして使う。
        /// </summary>
        public string RestaurantDestination { get; set; } = string.Empty;

        /// <summary>
        /// 注文する料理の名前（ベイクタウンのガストロノミー ファミリアでタマゴパワーがつく「フィスのコンポート」）。
        /// メニューの右のページの料理名を文字認識で読んで選ぶ。空欄なら DishIndex の位置を選ぶ。
        /// </summary>
        public string DishName { get; set; } = "フィスのコンポート";

        /// <summary>注文する料理の位置（一覧の上から 0 始まり）。料理名が空欄のときだけ使う。</summary>
        public int DishIndex { get; set; } = 1;

        /// <summary>食事の画面の右上に「タマゴパワー」が出たことを確かめる。出なければ止める。</summary>
        public bool CheckEggPower { get; set; } = true;

        /// <summary>食事の後、レストランと町を出てピクニックができる場所まで歩くルート（キャラクター移動で記録したルート名）。空欄なら歩かない。</summary>
        public string AfterMealRoute { get; set; } = string.Empty;

        /// <summary>話しかけてからメニューが出るまで A を押し続ける最大の時間（秒）。</summary>
        public int RestaurantMenuTimeoutSeconds { get; set; } = 20;

        /// <summary>注文した後、食事の会話を A で送り続ける時間（秒）。</summary>
        public int EatingSeconds { get; set; } = 25;

        // ---- 3. ピクニックを始める ----

        /// <summary>ピクニック画面になるまで待つ最大の時間（秒）。</summary>
        public int PicnicStartTimeoutSeconds { get; set; } = 20;

        // ---- 4. 卵ができるのを待つ ----

        /// <summary>バスケットを確かめる間隔（分）。</summary>
        public double EggWaitMinutes { get; set; } = 5;

        /// <summary>タマゴパワーが続く時間（分）。食事をしてからこの時間が過ぎるまで、バスケットを確かめ続ける。</summary>
        public double EggPowerMinutes { get; set; } = 30;

        /// <summary>待った後にバスケットの前まで歩くルート（キャラクター移動で記録したルート名）。空欄なら歩かない。</summary>
        public string BasketRoute { get; set; } = string.Empty;

        /// <summary>バスケットを調べるために A を押す最大の回数（受け取りの会話も A で送る。空のときや会話が終わったら途中でやめる）。</summary>
        public int BasketAPresses { get; set; } = 60;

        /// <summary>A をこの回数押してもバスケットの会話が出なければ「開かなかった」とみなし、向きを変えたりピクニックを開き直したりする。</summary>
        public int BasketOpenChecks { get; set; } = 4;

        /// <summary>バスケットが開かなかった時に、向きを変えるためスティックを倒す時間（ミリ秒）。</summary>
        public int BasketNudgeMilliseconds { get; set; } = 150;

        /// <summary>バスケットが続けてこの回数空だったら知らせる（止めはしない）。0 なら知らせない。</summary>
        public int EmptyBasketWarnCycles { get; set; } = 2;

        // ---- 5. 手持ちを整理する（親をボックスへ戻す） ----

        /// <summary>親を戻すボックス（1 始まり。0 なら孵化メニューで選んだ親のボックス）。</summary>
        public int ParentReturnBox { get; set; }

        // ---- 6. 孵化の準備 / 9. タマゴの補充 ----

        /// <summary>タマゴが入っているボックス（1 始まり）。ピクニックで受け取ったタマゴは空いているボックスに入る。</summary>
        public int EggBox { get; set; } = 1;

        /// <summary>タマゴを入れる手持ちの最初の位置（1〜6。ほのおのからだのポケモンを 1 番目に置く前提で既定は 2）。</summary>
        public int EggFirstPartySlot { get; set; } = 2;

        /// <summary>1 回に手持ちへ入れるタマゴの数（最大 5）。</summary>
        public int EggsPerBatch { get; set; } = 5;

        /// <summary>古いプロジェクトファイルの読み込み用。孵化用のポケモンは EggHatchSettings.Hatcher に移した。</summary>
        public string HatcherName { get; set; } = string.Empty;

        /// <summary>古いプロジェクトファイルの読み込み用（1 始まり。0 は未指定）。EggHatchSettings.Hatcher に移した。</summary>
        public int HatcherBox { get; set; }

        /// <summary>孵化用のポケモンの特性。ボックスの右の「とくせい」がこれと一致するポケモンだけを手持ちに加える。</summary>
        public string HatcherAbility { get; set; } = "ほのおのからだ";

        // ---- 7. 孵化（走り回る） ----

        /// <summary>ピクニック画面のままなら、ピクニックを終わるボタン（画面左下の案内）。</summary>
        public SwitchButton PicnicQuitButton { get; set; } = SwitchButton.Y;

        /// <summary>ピクニックを終わるボタンの後、「やめますか」の確認が出るまで待つ時間（ミリ秒）。</summary>
        public int PicnicQuitConfirmWaitMilliseconds { get; set; } = 2000;

        /// <summary>確認に A で答えた後、フィールドに戻るまで待つ時間（ミリ秒）。</summary>
        public int PicnicQuitDoneWaitMilliseconds { get; set; } = 7000;

        /// <summary>孵化を待つ最大の時間（分）。</summary>
        public double HatchTimeoutMinutes { get; set; } = 10;

        /// <summary>
        /// ピクニックの場所（バスケットの前でピクニックを終えたところ）から、走り回る場所（ベイクタウンの大通りなど）へ歩くルート。
        /// 空欄なら、そらをとぶで町へ飛んでから HatchRoute を歩く。
        /// </summary>
        public string WalkToHatchRoute { get; set; } = string.Empty;

        /// <summary>WalkToHatchRoute を歩いた後、町に着いたかをどう確かめるか。着いていなければそらをとぶで町へ飛ぶ。</summary>
        public HatchArrivalCheck ArrivalCheck { get; set; } = HatchArrivalCheck.Picnic;

        /// <summary>
        /// マップの町の色で確かめるとき、開いた直後のマップで主人公の印のまわり（半径 22〜40px、1280x720）にある町の色（建物の薄い赤）の割合がこの値以上なら町の中とみなす。
        /// 大通り 0.32、ピクニックの場所 0.07 だった。
        /// </summary>
        public double TownColorThreshold { get; set; } = 0.18;

        /// <summary>歩いた後、町（地図画像の町の位置）からこの距離（地図画像の px）以内にいれば着いたとみなす。</summary>
        public double HatchArrivalRadius { get; set; } = 40;

        /// <summary>そらをとぶで着いた町のポケモンセンターの前から、走り回る場所へ歩くルート。空欄ならその場で走る。</summary>
        public string HatchRoute { get; set; } = string.Empty;

        /// <summary>歩くルートがあっても、走り回る前に必ずそらをとぶで町（ポケモンセンターの前）へ飛ぶ。</summary>
        public bool AlwaysFlyBeforeHatch { get; set; }

        /// <summary>
        /// 古いプロジェクトファイルの読み込み用。false（飛ばずに HatchRoute をピクニックの場所から歩く）だったときは、
        /// HatchRoute を WalkToHatchRoute へ移す。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? FlyBeforeHatch { get; set; }

        /// <summary>ぐるぐる走るとき、スティックの向きを変える間隔（ミリ秒）。小さいほど小さな円になる。</summary>
        public int CircleStepMilliseconds { get; set; } = 120;

        /// <summary>「おや？」「うまれた」の会話を読む範囲を確かめる間隔（ミリ秒）。</summary>
        public int DialogCheckMilliseconds { get; set; } = 1500;

        // ---- 8. 色違いの確認 ----

        /// <summary>色違いのマーク（右上の名前の右のキラキラ）を探す範囲（1280x720 の座標）。</summary>
        public int ShinyMarkX { get; set; } = 1105;

        public int ShinyMarkY { get; set; } = 55;
        public int ShinyMarkWidth { get; set; } = 70;
        public int ShinyMarkHeight { get; set; } = 40;

        /// <summary>範囲の中の白い画素の割合がこの値以上なら色違い候補とする。</summary>
        public double ShinyMarkThreshold { get; set; } = 0.015;

        /// <summary>色違いでなかったポケモンを、孵化メニューで選んだ「孵化ポケモン」のボックスへ移す。</summary>
        public bool MoveHatchedToBox { get; set; }

        /// <summary>
        /// 色違いでなかった、この実行で孵ったポケモンを手持ちから逃がす（ボックスがいっぱいにならないように）。元に戻せないので初めはオフ。
        /// 逃がすのは、この実行でタマゴを入れた欄で孵ったと確かめられたポケモンだけ。色違い候補・迷うもの・孵化用・元の手持ちは逃がさない。
        /// </summary>
        public bool ReleaseHatched { get; set; }

        /// <summary>逃がすのは、色違いマークの値がしきい値のこの割合より小さいときだけ（迷うものは残す）。</summary>
        public double ReleaseMaxShinyRatio { get; set; } = 0.5;

        /// <summary>ポケモンを選んで A で出るメニューで、「逃がす」まで下を押す回数の目安（黄色のカーソルの文字で確かめるので、これより少し多く押せる）。</summary>
        public int ReleaseMenuDownPresses { get; set; } = 4;

        /// <summary>「本当に 逃がしますか?」で「はい」まで上を押す回数の目安（最初は「いいえ」にあるので 1。黄色のカーソルの文字で確かめる）。</summary>
        public int ReleaseConfirmUpPresses { get; set; } = 1;

        /// <summary>
        /// ボックスのタマゴが無くなったら、町へ移動するところから（レストラン → ピクニック → 孵化）やり直す。
        /// オフならそこで終わる（デバッグ用）。色違いが出たら、どちらでも止まる。
        /// </summary>
        public bool RepeatUntilShiny { get; set; }

        /// <summary>古いプロジェクトファイルなどの範囲外の値を直す。</summary>
        public void Normalize()
        {
            Parent1PartySlot = Math.Clamp(Parent1PartySlot, 1, 6);
            Parent2PartySlot = Math.Clamp(Parent2PartySlot, 1, 6);
            EggFirstPartySlot = Math.Clamp(EggFirstPartySlot, 1, 6);
            EggsPerBatch = Math.Clamp(EggsPerBatch, 1, 7 - EggFirstPartySlot);
            EggBox = Math.Max(1, EggBox);
            ParentReturnBox = Math.Max(0, ParentReturnBox);
            EggPowerMinutes = Math.Max(0, EggPowerMinutes);
            NoPowerEggTarget = Math.Max(1, NoPowerEggTarget);
            NoPowerStallMinutes = Math.Max(5, NoPowerStallMinutes);
            HatcherBox = Math.Max(0, HatcherBox);
            HatcherName ??= string.Empty;
            ReleaseMaxShinyRatio = ReleaseMaxShinyRatio is > 0 and <= 1 ? ReleaseMaxShinyRatio : 0.5;
            ReleaseMenuDownPresses = Math.Clamp(ReleaseMenuDownPresses, 0, 10);
            ReleaseConfirmUpPresses = Math.Clamp(ReleaseConfirmUpPresses, 0, 3);
            HatcherAbility ??= string.Empty;
            DishName ??= string.Empty;
            AfterMealRoute ??= string.Empty;
            // 1 個ごとに会話が 3 つ出るので、前の既定（12 回）では 10 個受け取る途中で終わる。
            BasketAPresses = BasketAPresses == 12 ? 60 : Math.Max(1, BasketAPresses);
            BasketOpenChecks = BasketOpenChecks <= 0 ? 4 : BasketOpenChecks;
            BasketNudgeMilliseconds = BasketNudgeMilliseconds <= 0 ? 150 : BasketNudgeMilliseconds;
            EmptyBasketWarnCycles = Math.Max(0, EmptyBasketWarnCycles);
            ButtonWaitMilliseconds = Math.Max(50, ButtonWaitMilliseconds);
            CursorWaitMilliseconds = Math.Max(50, CursorWaitMilliseconds);
            CircleStepMilliseconds = Math.Max(30, CircleStepMilliseconds);
            DialogCheckMilliseconds = Math.Max(300, DialogCheckMilliseconds);
            RestaurantDestination ??= string.Empty;
            RestaurantRoute ??= string.Empty;
            TownName ??= string.Empty;
            NearTownAreas ??= string.Empty;
            Parent1IconPng ??= Array.Empty<byte>();
            Parent2IconPng ??= Array.Empty<byte>();
            BasketRoute ??= string.Empty;
            HatchRoute ??= string.Empty;
            WalkToHatchRoute ??= string.Empty;
            if (FlyBeforeHatch == false && WalkToHatchRoute.Length == 0 && HatchRoute.Length > 0)
            {
                WalkToHatchRoute = HatchRoute;
                HatchRoute = string.Empty;
            }

            FlyBeforeHatch = null;
            HatchArrivalRadius = Math.Max(0, HatchArrivalRadius);
            if (!Enum.IsDefined(ArrivalCheck))
            {
                ArrivalCheck = HatchArrivalCheck.Picnic;
            }
            // 本物の色違いは 0.040〜0.044、通常は 0.000 だったので、前の既定（0.03）は見落としを防ぐため下げる。
            if (Math.Abs(ShinyMarkThreshold - 0.03) < 1e-9)
            {
                ShinyMarkThreshold = 0.015;
            }
        }
    }

    /// <summary>歩いて走り回る場所へ向かった後、町に着いたかの確かめ方。</summary>
    public enum HatchArrivalCheck
    {
        /// <summary>確かめない（着いたとみなす）。</summary>
        None = 0,

        /// <summary>メニューからピクニックを選ぶ。町の中なら「この場所で ピクニックは やめておこう」と出て始まらない。始まったら町の外。</summary>
        Picnic = 1,

        /// <summary>マップを開いて現在地を調べ、町から HatchArrivalRadius 以内なら着いた（地図画像と合わせる。今は現在地が見つからないことが多い）。</summary>
        Map = 2,

        /// <summary>マップを開いた直後、主人公の印のまわりが町の色（建物の薄い赤）かで確かめる。町のすぐ外の草地も見分けられる。</summary>
        MapColor = 3
    }
}