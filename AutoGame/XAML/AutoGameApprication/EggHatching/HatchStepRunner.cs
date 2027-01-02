using System.Diagnostics;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    /// <summary>止まった時にどうするか。</summary>
    public enum HatchFailureKind
    {
        /// <summary>読み違いやボタンが効かなかった時など。画面を閉じて同じ工程をやり直す。</summary>
        Retry,

        /// <summary>道に迷った時や孵化が進まない時など。そらをとぶで町へ戻って、その回をやり直す。</summary>
        Restart,

        /// <summary>色違い・取り違えのおそれ・設定の誤りなど。何も押さずに止めて知らせる。</summary>
        Stop
    }

    /// <summary>工程を続けられないとき（画面が想定と違う、ポケモンが見つからないなど）。既定では同じ工程をやり直す。</summary>
    public class HatchStepException : Exception
    {
        public HatchStepException(string message) : base(message)
        {
        }

        public virtual HatchFailureKind Kind => HatchFailureKind.Retry;
    }

    /// <summary>そらをとぶで町へ戻って、その回をやり直すとき。</summary>
    public sealed class HatchRestartException : HatchStepException
    {
        public HatchRestartException(string message) : base(message)
        {
        }

        public override HatchFailureKind Kind => HatchFailureKind.Restart;
    }

    /// <summary>何も押さずに止めて、人に知らせるとき。</summary>
    public class HatchStopException : HatchStepException
    {
        public HatchStopException(string message) : base(message)
        {
        }

        public override HatchFailureKind Kind => HatchFailureKind.Stop;
    }

    /// <summary>戦闘の相手が、色違いだった（探しているポケモンとは別の種類のことが多い）。Message に、捕まえられたかを入れる。</summary>
    public sealed class ShinyOpponentException : HatchStopException
    {
        public ShinyOpponentException(string message) : base(message)
        {
        }
    }

    /// <summary>色違い候補を見つけたので止めたとき。</summary>
    public sealed class ShinyFoundException : HatchStopException
    {
        public ShinyFoundException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// 自動孵化の工程（GameState）ごとの操作と判定。
    /// 画面を見ながら 1 つずつボタンを送る（押す → 待つ → 画面を判定）ので、終わるまで戻らない。バックグラウンドのスレッドから呼ぶ。
    /// コントローラーは呼び出す側で自動操作モード（EnterAutomaticMode）にしておく。
    ///
    /// 判定に使うもの:
    /// ・画面の種類とメニューのカーソル: TemplateVisionAnalyzer（VisionTemplates/SV/templates.json）
    /// ・ボックスのカーソル位置・ポケモンのいる欄・色違いマーク: BoxScreenVision（色で判定）
    /// ・ボックス名・右上のポケモン名・会話の文字: Windows の文字認識（WindowsOcrLabelReader）
    /// </summary>
    public sealed partial class HatchStepRunner
    {
        /// <summary>タマゴを選んだときに右上に出る名前。</summary>
        public const string EggName = "タマゴ";

        /// <summary>会話の文字（「おや？」「うまれた」など）を読む範囲。</summary>
        public static readonly Rect DialogArea = new(150, 530, 980, 170);

        /// <summary>ピクニック中の会話の場所。左下の操作の案内（しゃがむ、ピクニックをやめる など）を会話とまちがえないよう、その右だけを見る。</summary>
        public static readonly Rect PicnicDialogArea = new(260, 530, 870, 170);

        private const int PressMilliseconds = 100;

        private readonly SwitchController _controller;
        private readonly LatestFrameCopier _copyLatestFrame;
        private readonly IVisionAnalyzer? _analyzer;
        private readonly IMapLabelReader? _ocr;
        private readonly GameSettings _settings;
        private readonly GameControllerProfile? _profile;
        private readonly Action<string> _log;
        private readonly Func<string, CancellationToken, bool>? _confirm;
        private long _lastFrameNumber;
        private BoxPosition _lastCursor = BoxPosition.None;

        /// <param name="confirm">
        /// 操作を送る前に呼ぶ（Debug の「1操作ずつ確認」用）。false を返すとその操作は送らない。null なら確認しない。
        /// </param>
        public HatchStepRunner(
            SwitchController controller,
            LatestFrameCopier copyLatestFrame,
            IVisionAnalyzer? analyzer,
            IMapLabelReader? ocr,
            GameSettings settings,
            GameControllerProfile? profile,
            Action<string> log,
            Func<string, CancellationToken, bool>? confirm = null)
        {
            _controller = controller;
            _copyLatestFrame = copyLatestFrame;
            _analyzer = analyzer;
            _ocr = ocr;
            _settings = settings;
            _profile = profile;
            _log = log;
            _confirm = confirm;
        }

        /// <summary>直前に手持ちへ入れたタマゴの数（孵化・色違い確認で使う）。-1 は不明。</summary>
        public int EggsInParty { get; set; } = -1;

        /// <summary>タマゴパワーがついた時刻（卵待ちで、パワーが続く間だけバスケットを確かめるのに使う）。</summary>
        public DateTimeOffset? EggPowerStartedAt { get; set; }

        /// <summary>この実行で孵化させて確認した数。</summary>
        public int HatchedTotal { get; private set; }

        /// <summary>直前の孵化で孵ったタマゴの数（孵した数を数えるため）。-1 は不明（色違いの確認だけを実行したときなど）。</summary>
        private int _lastHatchedCount = -1;

        private EggHatchSettings Egg => _settings.EggHatch;

        /// <summary>孵化用のポケモンの名前（孵化メニューで選ぶ）。</summary>
        private string HatcherName => Egg.Hatcher.PokemonName ?? string.Empty;

        /// <summary>孵化用のポケモンのボックス（0 始まり）。指定が無ければ -1。</summary>
        private int HatcherBoxIndex => Egg.Hatcher.BoxIndex >= 0 && Egg.Hatcher.BoxIndex < BoxCount ? Egg.Hatcher.BoxIndex : -1;
        private HatchStepSettings S => _settings.EggHatch.Steps;

        public static string DisplayName(GameState state) => state switch
        {
            GameState.FlyToTown => "町へ移動する（そらをとぶ）",
            GameState.GatherParents => "親1・親2を手持ちに加える",
            GameState.GetEggPower => "卵パワーを得る（レストラン）",
            GameState.StartPicnic => "ピクニックを始める",
            GameState.WaitEggGeneration => "タマゴができるのを待つ",
            GameState.SetupParty => "手持ちを整理する（孵化用と親1を入れかえ）",
            GameState.PrepareHatching => "孵化の準備（タマゴを手持ちへ）",
            GameState.Hatching => "孵化（走り回る）",
            GameState.CheckShiny => "色違いの確認",
            GameState.RefillEgg => "タマゴの補充",
            GameState.Completed => "完了",
            _ => state.ToString()
        };

        /// <summary>工程を 1 つ実行し、次に行う工程を返す（全部終わったら Completed）。</summary>
        public GameState Run(GameState step, CancellationToken cancellationToken)
        {
            _log($"―― {DisplayName(step)} ――");
            switch (step)
            {
                case GameState.FlyToTown:
                    FlyToTown(cancellationToken);
                    return GameState.GatherParents;
                case GameState.GatherParents:
                    GatherParents(cancellationToken);
                    return GameState.GetEggPower;
                case GameState.GetEggPower:
                    GetEggPower(cancellationToken);
                    return GameState.StartPicnic;
                case GameState.StartPicnic:
                    StartPicnic(cancellationToken);
                    return GameState.WaitEggGeneration;
                case GameState.WaitEggGeneration:
                    WaitEggGeneration(cancellationToken);
                    return GameState.SetupParty;
                case GameState.SetupParty:
                    SetupParty(cancellationToken);
                    return GameState.PrepareHatching;
                case GameState.PrepareHatching:
                    EnsureHatcherInParty(false, cancellationToken);
                    if (MoveEggsToParty(cancellationToken) == 0)
                    {
                        throw new HatchStopException($"手持ちにも、ボックス{S.EggBox}から後ろのボックスにもタマゴが見つかりません。タマゴのボックスの設定を確認してください。");
                    }

                    return GameState.Hatching;
                case GameState.Hatching:
                    Hatch(cancellationToken);
                    return GameState.CheckShiny;
                case GameState.CheckShiny:
                    // 色違いが出たら ShinyFoundException で止まる。それ以外はタマゴを補充して続ける。
                    CheckShiny(cancellationToken);
                    return GameState.RefillEgg;
                case GameState.RefillEgg:
                    if (MoveEggsToParty(cancellationToken) > 0)
                    {
                        return GameState.Hatching;
                    }

                    CloseToField(cancellationToken);
                    if (IsPauseRequested)
                    {
                        _log("集めたタマゴを全部かえし終わったので、頼まれた切りかえのために止まります。");
                        throw new HatchPausedException();
                    }

                    if (TrySwitchToNext(cancellationToken))
                    {
                        return GameState.FlyToTown;
                    }

                    if (FinishWhenEggsRunOut)
                    {
                        _log(ShinyKept > 0
                            ? $"残りのタマゴをかえし終わったので終わります（この実行で {HatchedTotal} 匹孵し、色違い候補を {ShinyKept} 匹残しました）。"
                            : $"残りのタマゴをかえし終わったので終わります（この実行で {HatchedTotal} 匹孵しました）。");
                        if (S.RestorePartyAtEnd && _originalParty is not null)
                        {
                            RestoreOriginalParty(cancellationToken);
                            CloseToField(cancellationToken);
                        }

                        return GameState.Completed;
                    }

                    if (!S.RepeatUntilShiny)
                    {
                        _log($"ボックスのタマゴが無くなったので終わります（この実行で {HatchedTotal} 匹孵しました）。色違いが出るまで続けるときは「タマゴが無くなったら最初からやり直す」をオンにしてください。");
                        if (S.RestorePartyAtEnd && _originalParty is not null)
                        {
                            RestoreOriginalParty(cancellationToken);
                            CloseToField(cancellationToken);
                        }

                        return GameState.Completed;
                    }

                    _log("タマゴが無くなったので、町へ移動するところからやり直します（町の近くにいれば移動は飛ばします）。");
                    _eggBoxOffset = 0;
                    return GameState.FlyToTown;
                default:
                    throw new HatchStopException($"{step} は実行できる工程ではありません。");
            }
        }

        // ------------------------------------------------------------------
        // 0. 町へ移動する（そらをとぶ）
        // ------------------------------------------------------------------

        /// <summary>
        /// そらをとぶで町（ベイクタウン）へ移動する。マップを開いたら、まず全体図でプレイヤーの現在地を調べ、
        /// 町のあるエリア（ベイクタウンなら南6番エリア）か、近くとみなすエリアにいれば、マップを閉じて移動を飛ばす。
        /// 現在地が分からなければ、そのまま移動する。
        /// </summary>
        private void FlyToTown(CancellationToken cancellationToken)
        {
            string town = S.TownName.Trim();
            if (town.Length == 0)
            {
                _log("移動する町が設定されていないので、この工程は飛ばします。");
                return;
            }

            NavigationRunner navigation = CreateNavigationRunner();
            if (S.SkipFlyIfNearTown)
            {
                var nearAreas = new HashSet<string>(
                    S.NearTownAreas.Split(new[] { ',', '、', '，', ' ', '　' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                string? townArea = NavigationRunner.AreaOf(town);
                if (townArea is not null)
                {
                    nearAreas.Add(townArea);
                }

                if (nearAreas.Count == 0)
                {
                    _log($"「{town}」のエリアが地図画像に見つからないので、現在地は調べずに移動します。");
                }
                else
                {
                    Confirm("マップを開いて現在地を調べる", cancellationToken);
                    var here = navigation.LocatePlayer(cancellationToken);
                    if (here is null)
                    {
                        _log("現在地が分からなかったので、そのまま移動します。");
                    }
                    else
                    {
                        Point2d? townPosition = NavigationRunner.TownPosition(town);
                        double distance = townPosition is Point2d p ? Math.Sqrt(Math.Pow(p.X - here.Value.Position.X, 2) + Math.Pow(p.Y - here.Value.Position.Y, 2)) : double.NaN;
                        string where = $"地図画像の ({here.Value.Position.X:F0}, {here.Value.Position.Y:F0})・{here.Value.Area ?? "エリア不明"}" +
                                       (double.IsNaN(distance) ? "" : $"、「{town}」まで {distance:F0}px");
                        if ((here.Value.Area is { } area && nearAreas.Contains(area)) || distance <= S.NearTownRadius)
                        {
                            _log($"今は{where}で「{town}」の近くなので、そらをとぶは飛ばします。");
                            Press(SwitchButton.B, 800, "マップを閉じる", cancellationToken);
                            return;
                        }

                        _log($"今は{where}にいて、「{town}」の近く（{string.Join("・", nearAreas)}、または {S.NearTownRadius}px 以内）ではないので移動します。");
                    }
                }
            }

            FlyToTownStart(navigation, cancellationToken);
        }

        /// <summary>そらをとぶで町のポケモンセンターの前（レストランへ歩くルートの出発点）に着いた直後か。</summary>
        private bool _atTownStart;

        /// <summary>そらをとぶで町（ポケモンセンターの前に着く）へ移動する。</summary>
        private void FlyToTownStart(NavigationRunner navigation, CancellationToken cancellationToken)
        {
            string town = S.TownName.Trim();
            if (town.Length == 0)
            {
                throw new HatchStopException("そらをとぶで向かう町が設定されていません（「町へ移動する」の設定）。");
            }

            MapDestination destination = _settings.Navigation.FindDestination(town) ?? new MapDestination { Name = town };
            Confirm($"そらをとぶで「{town}」へ移動する", cancellationToken);
            // 戦闘中はマップが開かないので先に逃げる（逃げた後はその場で歩かず、すぐにマップを開く）。
            EscapeIfInBattle(cancellationToken);
            navigation.FlyTo(destination, cancellationToken);
            _atTownStart = true;
        }

        // ------------------------------------------------------------------
        // 1. 親1・親2を手持ちに加える
        // ------------------------------------------------------------------

        private sealed class ParentTarget
        {
            public ParentTarget(string label, PokemonBoxSelection selection, int slot, byte[] icon)
            {
                Label = label;
                Selection = selection;
                Slot = slot;
                IconPng = icon;
            }

            public string Label { get; }
            public PokemonBoxSelection Selection { get; }
            public int Slot { get; }
            public byte[] IconPng { get; }
            public string Name => Selection.PokemonName;

            /// <summary>手持ちの位置に入れたか。</summary>
            public bool Settled { get; set; }

            /// <summary>手持ちに入れた個体の言語（右上のニックネームの文字で見分ける）。</summary>
            public NameLanguage Language { get; set; }

            /// <summary>設定で指定した言語（Unknown は指定なし）。</summary>
            public NameLanguage RequiredLanguage => Selection.Language;

            /// <summary>この言語の個体を親にしてよいか。</summary>
            public bool Accepts(NameLanguage language) => RequiredLanguage == NameLanguage.Unknown || language == RequiredLanguage;

            /// <summary>設定で指定したボール（空は指定なし）。</summary>
            public string Ball => Selection.Ball ?? string.Empty;

            /// <summary>ログ用の名前（言語とボールの指定があれば付ける）。</summary>
            public string Describe => (Ball.Length == 0 ? string.Empty : $"{Ball}の") + (RequiredLanguage == NameLanguage.Unknown
                ? Name
                : $"{Name}（{PokemonNameMatcher.DisplayLanguage(RequiredLanguage)}）");
        }

        /// <summary>カーソルのポケモンが、親に指定したボールに入っているか。見分けられない時は使わない。</summary>
        private bool HasWantedBall(ParentTarget parent, string place, CancellationToken cancellationToken)
        {
            if (parent.Ball.Length == 0)
            {
                return true;
            }

            // 読みこみ中は灰色の仮のマークが出るので、見分けられるまで少しの間は読み直す。
            string? ball = null;
            double difference = 0;
            for (int i = 0; i < 6 && ball is null; i++)
            {
                if (i > 0)
                {
                    Sleep(250, cancellationToken);
                }

                using Mat frame = CaptureBase(cancellationToken);
                ball = BallIcons.Read(frame, out difference);
            }

            _log($"  {place}の{parent.Name}のボール: {ball ?? "見分けられません"}（差 {difference:F1}、指定: {parent.Ball}）");
            return ball == parent.Ball;
        }

        /// <summary>2 匹の親の言語が分かっていて違えば国際孵化。</summary>
        private static bool IsInternational(IReadOnlyList<ParentTarget> parents) =>
            parents.All(parent => parent.Settled && parent.Language != NameLanguage.Unknown) &&
            parents[0].Language != parents[1].Language;

        private bool ParentsDone(IReadOnlyList<ParentTarget> parents) =>
            parents.All(parent => parent.Settled) &&
            (!S.PreferInternational || IsInternational(parents) || _noInternationalPair ||
             parents.All(parent => parent.RequiredLanguage != NameLanguage.Unknown));

        /// <summary>この実行で、ボックスを探しても国際孵化になる組み合わせが無かった（次の回からは探さない）。</summary>
        private bool _noInternationalPair;

        /// <summary>親の名前と一致したが、その時は入れかえなかった個体（国際孵化の組み合わせに後で使う）。</summary>
        private readonly List<(ParentTarget Parent, int Box, BoxPosition Cell, NameLanguage Language)> _alternates = new();

        /// <summary>今探しているボックスの位置（ボックス名が読めなかったときは -1）。</summary>
        private int _currentBoxIndex = -1;

        private void GatherParents(CancellationToken cancellationToken)
        {
            RequireOcr("ボックスの親を名前で探す");
            var parents = new List<ParentTarget>
            {
                new("親1", Egg.Parent1, S.Parent1PartySlot - 1, S.Parent1IconPng),
                new("親2", Egg.Parent2, S.Parent2PartySlot - 1, S.Parent2IconPng)
            };
            foreach (ParentTarget parent in parents)
            {
                if (string.IsNullOrWhiteSpace(parent.Name))
                {
                    throw new HatchStopException($"{parent.Label}のポケモンが決まっていません。孵化メニューかこの画面の設定で選んでください。");
                }
            }

            if (parents[0].Slot == parents[1].Slot)
            {
                throw new HatchStopException("親1と親2を入れる手持ちの位置が同じです。別の位置にしてください。");
            }

            OpenBox(cancellationToken);
            if (S.RestorePartyAtEnd && _originalParty is null)
            {
                // 最初の回だけ、孵化を始める前の手持ちを覚えておく（終わったら同じ並びに戻す）。
                RecordOriginalParty(cancellationToken);
            }

            var icons = new List<IconFeature>();
            try
            {
                foreach (ParentTarget parent in parents)
                {
                    if (DecodeIcon(parent.IconPng) is { } icon)
                    {
                        icons.Add(icon);
                    }
                }

                // まず手持ちを読み、親がもういればそのまま使う（前回の続きなど）。違う位置にいれば指定の位置へ入れかえる。
                foreach (ParentTarget parent in parents)
                {
                    var excluded = new HashSet<int>(parents.Where(other => other.Settled).Select(other => other.Slot));
                    int inParty = FindParentInParty(parent, excluded, cancellationToken);
                    if (inParty < 0)
                    {
                        continue;
                    }

                    if (inParty != parent.Slot)
                    {
                        _log($"{parent.Label}「{parent.Name}」が手持ち{inParty + 1}にいるので、手持ち{parent.Slot + 1}へ入れかえます。");
                        MovePokemon(BoxPosition.PartySlot(inParty), BoxPosition.PartySlot(parent.Slot), cancellationToken);
                    }

                    parent.Language = VerifyParentInParty(parent, cancellationToken);
                    parent.Settled = true;
                    _log($"{parent.Label}「{parent.Name}」はもう手持ち{parent.Slot + 1}にいます（{PokemonNameMatcher.DisplayLanguage(parent.Language)}）。");
                }

                // 親を手持ちに入れる前に、ほかの手持ちを親・孵化用のポケモンのボックス以外へ預けておく（手持ち1 だけは残す）。
                // 入れかえで手持ちのポケモンが親のマスに入り、親のボックスが満杯になって親を戻せなくなるのを防ぐ。
                // 手持ち1 に孵化用のポケモンがいれば、親1と入れかわって孵化用のポケモンのボックスに入る。
                if (S.DepositBeforeGather && parents.Select(parent => parent.Slot).OrderBy(slot => slot).SequenceEqual(new[] { 0, 1 }))
                {
                    var keepSlots = new HashSet<int>(parents.Where(parent => parent.Settled).Select(parent => parent.Slot)) { 0 };
                    DepositPartyExcept(keepSlots, cancellationToken, keepEggs: true, avoidReserved: true);
                }

                if (parents.All(parent => parent.Settled) && S.PreferInternational && !IsInternational(parents) && _noInternationalPair)
                {
                    _log("国際孵化になる組み合わせは、この実行の前の回にボックスを探して見つからなかったので、今の親のまま続けます。");
                }

                // ボックスの中を隅々まで探し、親1・親2のどちらでも見つけたらその場で手持ちに加える。
                // 国際孵化を選ぶときは、2 匹そろっても同じ言語なら、言語の違う個体が見つかるまで探し続ける。
                var searched = new HashSet<int>();
                _alternates.Clear();
                _currentBoxIndex = -1;

                // まず孵化メニューで選んだ親のボックスを探す。ボックスが決まっていない親は、前の回に親を預けた
                // 孵化用のポケモンのボックスと、前の回に見つけたボックスから探す。
                IEnumerable<int> firstBoxes = parents.Select(parent => parent.Selection.BoxIndex);
                if (parents.Any(parent => parent.Selection.BoxIndex < 0))
                {
                    firstBoxes = firstBoxes.Append(HatcherBoxIndex).Concat(_foundParentBoxes.Values);
                }

                foreach (int box in firstBoxes.Where(box => box >= 0 && box < BoxCount).Distinct())
                {
                    if (ParentsDone(parents))
                    {
                        break;
                    }

                    GoToBox(box, cancellationToken);
                    _currentBoxIndex = box;
                    SearchBoxForParents(BoxName(box), parents, icons, cancellationToken);
                    searched.Add(box);
                }

                // 見つからなければ、今のボックスから R で順に全部のボックスを回る（ボックス名で移動はしない）。
                // 空のボックスと、もう探したボックスはすぐに次へ進む。
                bool anyUnknown = parents.Any(parent => parent.Selection.BoxIndex < 0 || parent.Selection.BoxIndex >= BoxCount);
                if (!ParentsDone(parents) && (S.SearchAllBoxes || anyUnknown))
                {
                    _log(parents.All(parent => parent.Settled)
                        ? "国際孵化になる組み合わせを探して、ほかのボックスも R で順に探します。"
                        : "ほかのボックスを R で順に探します。");
                    int previous = -1;
                    for (int i = 0; i < BoxCount && !ParentsDone(parents); i++)
                    {
                        if (i > 0)
                        {
                            Press(SwitchButton.R, 700, "次のボックスへ", cancellationToken);
                        }

                        MoveCursorForBoxName(cancellationToken);
                        using Mat frame = CaptureBase(cancellationToken);
                        (string text, int index) = ReadBoxName(frame);
                        index = Disambiguate(index, previous < 0 ? -1 : (previous + 1) % BoxCount);
                        previous = index;
                        string label = index >= 0 ? BoxName(index) : $"ボックス「{PokemonNameMatcher.Display(text)}」";
                        if (index >= 0 && searched.Contains(index))
                        {
                            _log($"{label}はもう探したので次へ進みます。");
                            continue;
                        }

                        _currentBoxIndex = index;
                        SearchBoxForParents(label, parents, icons, cancellationToken);
                        if (index >= 0)
                        {
                            searched.Add(index);
                        }
                    }
                }

                // ボックスのどこにもいなかった親だけ、手持ちを確かめる（前回の続きで手持ちに残っている場合）。
                var settledSlots = new HashSet<int>(parents.Where(parent => parent.Settled).Select(parent => parent.Slot));
                foreach (ParentTarget parent in parents.Where(parent => !parent.Settled))
                {
                    _log($"{parent.Label}「{parent.Name}」がボックスにいないので、手持ちを確かめます。");
                    int inParty = FindParentInParty(parent, settledSlots, cancellationToken);
                    if (inParty < 0)
                    {
                        if (S.SearchAllBoxes || anyUnknown)
                        {
                            BringParentFromHome(parent, cancellationToken);
                        }

                        throw ParentMissing(
                            $"{parent.Label}「{parent.Describe}」がボックスにも手持ちにも見つかりません。" +
                            (parent.RequiredLanguage == NameLanguage.Unknown ? "" : "（国の指定に合う個体がいません。国を「指定なし」にすると、ほかの国の個体も使います）") +
                            (S.SearchAllBoxes ? "" : "ほかのボックスも探すときは「全部のボックスを探す」をオンにしてください。"),
                            parent.Describe, S.SearchAllBoxes || anyUnknown, cancellationToken);
                    }

                    if (inParty == parent.Slot)
                    {
                        _log($"{parent.Label}「{parent.Name}」は手持ち{parent.Slot + 1}にいます。");
                    }
                    else
                    {
                        _log($"{parent.Label}「{parent.Name}」は手持ち{inParty + 1}にいるので、手持ち{parent.Slot + 1}へ入れかえます。");
                        MovePokemon(BoxPosition.PartySlot(inParty), BoxPosition.PartySlot(parent.Slot), cancellationToken);
                    }

                    parent.Language = VerifyParentInParty(parent, cancellationToken);
                    parent.Settled = true;
                    settledSlots.Add(parent.Slot);
                }

                _parentSearchMisses = 0;

                // 探している途中で、もう一方の親がまだ決まっていなかったために入れかえなかった個体を使って、国際孵化の組み合わせにする。
                if (S.PreferInternational && !IsInternational(parents) && parents.All(parent => parent.Settled))
                {
                    foreach (var alternate in _alternates)
                    {
                        ParentTarget other = parents[0] == alternate.Parent ? parents[1] : parents[0];
                        if (alternate.Box < 0 || alternate.Language == NameLanguage.Unknown || alternate.Language == other.Language ||
                            (alternate.Parent.Language != other.Language && alternate.Parent.Language != NameLanguage.Unknown))
                        {
                            continue;
                        }

                        _log($"{alternate.Parent.Label}を、前に見つけた{BoxName(alternate.Box)}の{alternate.Cell}の個体（{PokemonNameMatcher.DisplayLanguage(alternate.Language)}）と入れかえます（国際孵化）。");
                        GoToBox(alternate.Box, cancellationToken);
                        (string nickname, string species) = ReadSelectedName(alternate.Cell, cancellationToken);
                        if (!IsName(nickname, species, alternate.Parent.Name) || PokemonNameMatcher.LanguageOf(nickname) != alternate.Language)
                        {
                            _log($"  {alternate.Cell}の個体が変わっていたので使いません（{PokemonNameMatcher.Display(nickname)}）。");
                            continue;
                        }

                        MovePokemon(alternate.Cell, BoxPosition.PartySlot(alternate.Parent.Slot), cancellationToken);
                        alternate.Parent.Language = VerifyParentInParty(alternate.Parent, cancellationToken);
                        break;
                    }

                    if (!IsInternational(parents))
                    {
                        _noInternationalPair = true;
                    }
                }

                if (S.PreferInternational)
                {
                    string languages = $"親1: {PokemonNameMatcher.DisplayLanguage(parents[0].Language)}、親2: {PokemonNameMatcher.DisplayLanguage(parents[1].Language)}";
                    _log(IsInternational(parents)
                        ? $"国際孵化になる組み合わせです（{languages}）。"
                        : $"国際孵化になる組み合わせ（言語の違う親）は見つかりませんでした。このまま続けます（{languages}）。");
                }

                // 親1・親2の位置以外の手持ちは、全部ボックスへ預ける。
                if (DepositPartyExcept(settledSlots, cancellationToken, keepEggs: true, avoidReserved: true) > 0)
                {
                    foreach (ParentTarget parent in parents)
                    {
                        int at = FindInParty(parent.Name, new HashSet<int>(), cancellationToken);
                        if (at < 0)
                        {
                            throw new HatchStopException($"手持ちを預けた後、{parent.Label}「{parent.Name}」が手持ちに見つかりません。");
                        }

                        if (at != parent.Slot)
                        {
                            _log($"手持ちが上に詰まり、{parent.Label}「{parent.Name}」は手持ち{at + 1}にいます。");
                        }
                    }
                }
            }
            finally
            {
                foreach (IconFeature icon in icons)
                {
                    icon.Dispose();
                }
            }

            VerifyPartyBeforePicnic(parents.Select(parent => parent.Name), cancellationToken);

            // 受け取ったタマゴは最後に開いていたボックスの空きから入るので、タマゴを入れるボックスを開いてから閉じる。
            // タマゴと孵ったポケモンがそのボックスにまとまり、親や孵化用のポケモンのボックスに混ざらない。
            OpenEggLandingBox(cancellationToken);

            // バスケットで受け取ったタマゴは、手持ちがいっぱいなら最後に開いていたボックスの空きから入るので、そのボックスを覚えておく。
            MoveCursorForBoxName(cancellationToken);
            using (Mat lastBox = CaptureBase(cancellationToken))
            {
                (string text, int index) = ReadBoxName(lastBox);
                _eggLandingBox = index;
                _eggBoxOffset = 0;
                _log(index >= 0
                    ? $"最後に開いていたボックスは{BoxName(index)}です。受け取ったタマゴはここから探します。"
                    : $"最後に開いていたボックスの名前が読めません（{PokemonNameMatcher.Display(text)}）。タマゴは設定のボックスから探します。");
            }

            _log("親1・親2を手持ちに加えました。");
            CloseToField(cancellationToken);
        }

        /// <summary>
        /// 今のボックスのポケモンを全部順に選び、右上の名前がまだ手持ちに入れていない親（親1 → 親2 の順に比べる）と
        /// 一致したら、その場で手持ちへ移す。見本のアイコンがあれば、似ているマスから先に確かめる。
        /// 国際孵化を選ぶときは、2 匹とも同じ言語なら、もう一方の親と言語の違う個体を見つけた時点で入れかえる
        /// （入れかえた個体はそのマスへ戻る）。
        /// </summary>
        private void SearchBoxForParents(string boxLabel, IReadOnlyList<ParentTarget> parents, IReadOnlyList<IconFeature> icons, CancellationToken cancellationToken)
        {
            List<BoxPosition> cells = OccupiedCells(cancellationToken);
            if (_homeArrival is { } placed && placed.Box >= 0 && placed.Box == _currentBoxIndex && !cells.Contains(placed.Cell))
            {
                // HOME から置いたマスは分かっているので、空きに見えても確かめる。
                cells.Insert(0, placed.Cell);
            }

            if (cells.Count == 0)
            {
                _log($"{boxLabel}は空なので次へ進みます。");
                return;
            }

            if (icons.Count > 0 && cells.Count > 1)
            {
                using Mat frame = CaptureBase(cancellationToken);
                var scored = cells.Select(cell => (Cell: cell, Score: icons.Max(icon => BoxScreenVision.IconSimilarity(frame, cell, icon))))
                    .OrderByDescending(item => item.Score)
                    .ToList();
                cells = scored.Select(item => item.Cell).ToList();
                _log("見本のアイコンに似ている順: " + string.Join("、", scored.Take(3).Select(item => $"{item.Cell}（{item.Score:F2}）")));
            }

            _log($"{boxLabel}のポケモンのいるマス {cells.Count} 個を確かめます。");
            foreach (BoxPosition cell in cells)
            {
                if (ParentsDone(parents))
                {
                    return;
                }

                (string nickname, string species) = ReadSelectedName(cell, cancellationToken);
                NameLanguage language = PokemonNameMatcher.LanguageOf(nickname);
                _log($"  {cell}: {PokemonNameMatcher.Display(nickname)} / {PokemonNameMatcher.Display(species)}（{PokemonNameMatcher.DisplayLanguage(language)}）");
                if (_homeArrival is { } arrival && IsName(nickname, species, arrival.Name))
                {
                    LearnBallOfArrival(cell, cancellationToken);
                }

                ParentTarget? found = parents.FirstOrDefault(parent => !parent.Settled && IsName(nickname, species, parent.Name) && parent.Accepts(language) &&
                                                                          HasWantedBall(parent, cell.ToString(), cancellationToken));
                if (found is not null)
                {
                    _log($"{found.Label}「{found.Name}」を{boxLabel}の{cell}で見つけました。手持ち{found.Slot + 1}へ移します。");
                    MovePokemon(cell, BoxPosition.PartySlot(found.Slot), cancellationToken);
                    found.Language = VerifyParentInParty(found, cancellationToken);
                    found.Settled = true;
                    if (_currentBoxIndex >= 0)
                    {
                        _foundParentBoxes[found.Label] = _currentBoxIndex;
                    }

                    continue;
                }

                if (!S.PreferInternational || language == NameLanguage.Unknown)
                {
                    continue;
                }

                // ボールの指定があれば、そのボールの個体だけを入れかえに使う。
                List<ParentTarget> usable = parents.Where(parent => parent.Settled && IsName(nickname, species, parent.Name) && HasWantedBall(parent, cell.ToString(), cancellationToken)).ToList();

                // 2 匹とも手持ちにいて同じ言語なら、もう一方と言語の違う個体と入れかえる。
                // もう一方がまだ決まっていなくて入れかえられないときは、覚えておいて最後に使う。
                foreach (ParentTarget parent in usable.Where(parent => parent.RequiredLanguage == NameLanguage.Unknown && parent.Language != language))
                {
                    _alternates.Add((parent, _currentBoxIndex, cell, language));
                }

                foreach (ParentTarget parent in usable)
                {
                    ParentTarget other = parents[0] == parent ? parents[1] : parents[0];
                    bool sameAsOther = parent.Language == other.Language || parent.Language == NameLanguage.Unknown;
                    if (!parent.Settled || !other.Settled || other.Language == NameLanguage.Unknown || parent.RequiredLanguage != NameLanguage.Unknown ||
                        !sameAsOther || language == other.Language || !IsName(nickname, species, parent.Name))
                    {
                        continue;
                    }

                    _log($"{parent.Label}を、{other.Label}（{PokemonNameMatcher.DisplayLanguage(other.Language)}）と言語の違う{boxLabel}の{cell}の個体" +
                         $"（{PokemonNameMatcher.DisplayLanguage(language)}）と入れかえます（国際孵化）。");
                    MovePokemon(cell, BoxPosition.PartySlot(parent.Slot), cancellationToken);
                    parent.Language = VerifyParentInParty(parent, cancellationToken);
                    break;
                }
            }

            List<ParentTarget> missing = parents.Where(parent => !parent.Settled).ToList();
            if (missing.Count > 0)
            {
                _log($"{boxLabel}に{string.Join("・", missing.Select(parent => $"{parent.Label}「{parent.Name}」"))}はいませんでした。");
            }
        }

        /// <summary>手持ちの位置に親が入ったか名前で確かめ、その個体の言語を返す。</summary>
        private NameLanguage VerifyParentInParty(ParentTarget parent, CancellationToken cancellationToken)
        {
            (string nickname, string species) = ReadSelectedName(BoxPosition.PartySlot(parent.Slot), cancellationToken);
            if (!IsName(nickname, species, parent.Name))
            {
                throw new HatchStepException(
                    $"手持ち{parent.Slot + 1}に{parent.Label}「{parent.Name}」を入れられませんでした（右上の名前: {PokemonNameMatcher.Display(nickname)} / {PokemonNameMatcher.Display(species)}）。");
            }

            return PokemonNameMatcher.LanguageOf(nickname);
        }


        /// <summary>手持ちから親（名前が一致し、言語の指定があればその言語）を探す。いなければ -1。</summary>
        private int FindParentInParty(ParentTarget parent, ISet<int> excludedSlots, CancellationToken cancellationToken)
        {
            for (int slot = 0; slot < BoxScreenVision.PartyCount; slot++)
            {
                if (excludedSlots.Contains(slot))
                {
                    continue;
                }

                BoxPosition position = BoxPosition.PartySlot(slot);
                MoveCursor(position, cancellationToken);
                using Mat frame = CaptureBase(cancellationToken);
                if (!BoxScreenVision.IsOccupied(frame, position))
                {
                    continue;
                }

                (string nickname, string species) = ReadNames(frame);
                if (!IsName(nickname, species, parent.Name))
                {
                    continue;
                }

                NameLanguage language = PokemonNameMatcher.LanguageOf(nickname);
                if (parent.Accepts(language))
                {
                    if (HasWantedBall(parent, $"手持ち{slot + 1}", cancellationToken))
                    {
                        return slot;
                    }

                    continue;
                }

                _log($"手持ち{slot + 1}は{parent.Label}「{parent.Name}」ですが、{PokemonNameMatcher.DisplayLanguage(language)}なので使いません（指定: {PokemonNameMatcher.DisplayLanguage(parent.RequiredLanguage)}）。");
            }

            return -1;
        }

        /// <summary>手持ちから名前の一致するポケモンを探す。いなければ -1。</summary>
        private int FindInParty(string name, ISet<int> excludedSlots, CancellationToken cancellationToken)
        {
            for (int slot = 0; slot < BoxScreenVision.PartyCount; slot++)
            {
                if (excludedSlots.Contains(slot))
                {
                    continue;
                }

                BoxPosition position = BoxPosition.PartySlot(slot);
                MoveCursor(position, cancellationToken);
                using Mat frame = CaptureBase(cancellationToken);
                if (!BoxScreenVision.IsOccupied(frame, position))
                {
                    continue;
                }

                (string nickname, string species) = ReadNames(frame);
                if (IsName(nickname, species, name))
                {
                    return slot;
                }
            }

            return -1;
        }

        // ------------------------------------------------------------------
        // 2. 卵パワーを得る
        // ------------------------------------------------------------------

        /// <summary>レストランのメニューの料理の数。</summary>
        private const int RestaurantDishCount = 5;

        /// <summary>メニューの右のページの料理名。</summary>
        private static readonly Rect DishTitleArea = new(680, 165, 360, 40);

        /// <summary>メニューの右のページの食事パワーの一覧。</summary>
        private static readonly Rect DishPowerArea = new(680, 360, 540, 130);

        /// <summary>食事の画面（料理の絵）の右上の食事パワーの一覧。</summary>
        private static readonly Rect MealPowerArea = new(790, 15, 480, 150);

        /// <summary>メニューの右上の、残りのお金と LP。</summary>
        private static readonly Rect WalletArea = new(880, 8, 390, 40);

        /// <summary>読んだ文字から「お金 348円・750054LP」の形にする（同じ金額が 2 回読まれたり、「LP」が「しP」になったりする）。数字が無ければそのまま。</summary>
        internal static string FormatWallet(string text)
        {
            string normalized = text.Normalize(System.Text.NormalizationForm.FormKC).Replace(",", "");
            var yen = System.Text.RegularExpressions.Regex.Match(normalized, @"(\d+)\s*円");
            var lp = System.Text.RegularExpressions.Regex.Match(normalized, @"(\d+)\s*[LlIしレ]\s*P");
            return !yen.Success && !lp.Success ? text.Trim()
                : string.Join("・", new[] { yen.Success ? $"{yen.Groups[1].Value}円" : "", lp.Success ? $"{lp.Groups[1].Value}LP" : "" }.Where(part => part.Length > 0));
        }

        /// <summary>注文した後の「おこづかいで払う / LPで払う / やめる」。</summary>
        private static readonly Rect PaymentChoiceArea = new(930, 345, 220, 155);

        /// <summary>「LPで払う」の行の、文字の無い右の端。</summary>
        internal static readonly Rect LpChoiceArea = new(1085, 408, 60, 32);

        /// <summary>選ばれている行の黄色か。</summary>
        internal static bool IsYellowRow(Mat frame, Rect area)
        {
            using var row = new Mat(frame, area);
            Scalar mean = Cv2.Mean(row);
            return mean.Val2 > 170 && mean.Val1 > 140 && mean.Val0 < 110;
        }

        /// <summary>お金が足りない時の店員の会話「……お客さま 所持金の ご確認を お願いします」か。</summary>
        private static bool IsShortOfMoney(string dialog) =>
            dialog.Contains("所持金", StringComparison.Ordinal) || dialog.Contains("ご確認を", StringComparison.Ordinal);

        /// <summary>「所持金の ご確認を」の会話を閉じてメニューに戻し、同じ料理を LP で注文し直す（「LPで払う」にカーソルを合わせる所まで。決めるのは呼んだ側の A）。</summary>
        private void OrderAgainWithLp(CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            // メニューの値段も会話の範囲に写るので、文字の有無ではなく「所持金の ご確認を」の文で見分ける。
            int closed = 0;
            while (closed < 2)
            {
                if (clock.Elapsed.TotalSeconds > S.RestaurantMenuTimeoutSeconds)
                {
                    throw new HatchStepException("お金が足りないと言われた後、レストランのメニューに戻りません。");
                }

                if (IsShortOfMoney(ReadDialog(cancellationToken)))
                {
                    // メニューに戻った後に A を押すと、また注文してしまうので、この会話が出ている時だけ押す。
                    closed = 0;
                    Press(SwitchButton.A, 900, "会話を送る", cancellationToken);
                    continue;
                }

                closed = Analyze(cancellationToken).Screen == GameScreen.RestaurantMenu ? closed + 1 : 0;
                Sleep(400, cancellationToken);
            }

            SelectDish(cancellationToken);
            Press(SwitchButton.A, 1000, "料理を注文する", cancellationToken);
            clock.Restart();
            while (true)
            {
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    if (ReadText(frame, PaymentChoiceArea).Contains('払'))
                    {
                        break;
                    }
                }

                if (clock.Elapsed.TotalSeconds > 8)
                {
                    throw new HatchStepException("「LPで払う」の選択肢が出ません。");
                }

                Sleep(400, cancellationToken);
            }

            Press(SwitchButton.DpadDown, 600, "「LPで払う」を選ぶ", cancellationToken);
            using Mat chosen = CaptureBase(cancellationToken);
            if (!IsYellowRow(chosen, LpChoiceArea))
            {
                throw new HatchStepException("「LPで払う」にカーソルが合いません（支払いはしていません）。");
            }
        }

        private void GetEggPower(CancellationToken cancellationToken)
        {
            RequireAnalyzer("レストランのメニュー画面");
            // 町へは最初の工程（そらをとぶ）で着いているので、ここではレストランまで歩くだけ。
            string routeName = S.RestaurantRoute;
            if (string.IsNullOrWhiteSpace(routeName) && !string.IsNullOrWhiteSpace(S.RestaurantDestination))
            {
                // 古い設定: 目的地の「着いた後のルート」を歩くルートとして使う（そらをとぶはしない）。
                routeName = _settings.Navigation.FindDestination(S.RestaurantDestination)?.RouteAfterArrival ?? string.Empty;
            }

            MovementRoute? route = null;
            if (!string.IsNullOrWhiteSpace(routeName))
            {
                route = _settings.Navigation.FindRoute(routeName)
                    ?? throw new HatchStopException($"キャラクター移動にルート「{routeName}」がありません。");
            }

            // ルートはポケモンセンターの前から歩くので、そらをとぶで着いた直後でなければ（最初の工程で移動を飛ばしたときなど）、
            // 先にそらをとぶで出発点へ戻る。歩いている人にぶつかってメニューが出なければ、そらをとぶからやり直す。
            int attempts = route is null ? 1 : Math.Max(1, S.RestaurantRouteAttempts);
            for (int attempt = 1; ; attempt++)
            {
                if (route is not null)
                {
                    if (!_atTownStart)
                    {
                        _log("レストランへのルートの出発点（ポケモンセンターの前）へ、そらをとぶで移動します。");
                        FlyToTownStart(CreateNavigationRunner(), cancellationToken);
                    }

                    Confirm($"ルート「{route.Name}」でレストランの店員の前まで歩く", cancellationToken);
                    _atTownStart = false;
                    CreateNavigationRunner().PlayRoute(route, cancellationToken);
                }

                if (WaitRestaurantMenu(cancellationToken))
                {
                    break;
                }

                if (attempt >= attempts)
                {
                    throw new HatchStepException(
                        "レストランのメニューが出ません。店に入ったか（ドアから入ると店員の会話が始まります）確認してください。" +
                        (route is null ? "" : $"（ルートを {attempts} 回歩き直しました）"));
                }

                _log($"レストランのメニューが出ないので、そらをとぶからやり直します（{attempt + 1}/{attempts} 回目）。");
                FinishDialog(cancellationToken);
            }

            SelectDish(cancellationToken);
            string wallet;
            using (Mat menu = CaptureBase(cancellationToken))
            {
                wallet = FormatWallet(ReadText(menu, WalletArea));
            }

            _log($"残りのお金と LP: {wallet}");
            Press(SwitchButton.A, 1000, "料理を注文する", cancellationToken);
            bool paidWithLp = false;

            // 支払いの選択（おこづかいで払う が最初に選ばれている）と食事の会話を A で送りながら、
            // 食事の画面の右上に「タマゴパワー」が出るか、「またのご来店を…」の会話が出るまで待つ。
            _log($"食事の会話を A で送ります（最大 {S.EatingSeconds} 秒）。");
            bool eggPower = false;
            bool farewell = false;
            int quietReads = 0;
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < S.EatingSeconds && !farewell)
            {
                // 会話が終わった後に A を押し続けると、店員にまた話しかけてメニューが出てしまう。
                // メニューに戻っていたら B で閉じて終わる。
                if (eggPower && Analyze(cancellationToken).Screen == GameScreen.RestaurantMenu)
                {
                    _log("食事の後にまたメニューが出たので、B で閉じて終わります。");
                    Press(SwitchButton.B, 700, "メニューを閉じる", cancellationToken);
                    break;
                }

                using (Mat frame = CaptureBase(cancellationToken))
                {
                    if (!eggPower)
                    {
                        string powers = ReadText(frame, MealPowerArea);
                        if (PokemonNameMatcher.Matches(powers, "タマゴパワー"))
                        {
                            eggPower = true;
                            EggPowerStartedAt = DateTimeOffset.UtcNow;
                            _eggsThisPower = 0;
                            _log($"食事の画面にタマゴパワーが出ました: {powers}");
                        }
                    }

                    string dialog = ReadText(frame, DialogArea);
                    if (!eggPower && IsShortOfMoney(dialog))
                    {
                        if (S.PayWithLpWhenShort && !paidWithLp)
                        {
                            paidWithLp = true;
                            string notice = $"💰 お金が足りないので、食事代を LP で払って続けます（残りのお金と LP: {wallet}）。";
                            _log(notice);
                            OrderAgainWithLp(cancellationToken);
                            Warn(notice);
                            clock.Restart();
                            continue;
                        }

                        // 町からやり直しても同じなので、ここで止めて知らせる。
                        RecoverToField(cancellationToken);
                        throw new HatchStopException($"💰 お金{(paidWithLp ? "も LP も" : "が")}足りなくて、レストランで食事ができませんでした（残りのお金と LP: {wallet}）。お金をためてから、もう一度始めてください。");
                    }

                    if (dialog.Contains("来店", StringComparison.Ordinal) || dialog.Contains("お待ちして", StringComparison.Ordinal))
                    {
                        farewell = true;
                        _log($"食事が終わりました: {dialog}");
                    }

                    // タマゴパワーを見た後、会話の欄に文字が無い状態が続けば、会話は終わってフィールドに戻っている。
                    quietReads = eggPower && string.IsNullOrWhiteSpace(dialog) && string.IsNullOrWhiteSpace(ReadText(frame, MealPowerArea)) ? quietReads + 1 : 0;
                    if (quietReads >= 3)
                    {
                        _log("会話が終わったので、A を送るのをやめます。");
                        break;
                    }
                }

                // パワーの画面は A を押すまで進まない。支払いの選択は最初の「おこづかいで払う」のまま A で決める（LP でも払える）。
                Press(SwitchButton.A, 700, "会話を送る", cancellationToken);
            }

            // 「またのご来店を…」などの残りの会話は A で送る。フィールドの B は「しゃがむ」なので押さない
            // （しゃがんだまま歩くと遅く、ルートが途中で止まる）。
            FinishDialog(cancellationToken);

            if (!eggPower)
            {
                if (S.CheckEggPower)
                {
                    throw new HatchRestartException("食事の画面に「タマゴパワー」が出ませんでした。料理の名前や、食事の会話を送る時間を確認してください。");
                }

                EggPowerStartedAt = DateTimeOffset.UtcNow;
                _eggsThisPower = 0;
                _log("タマゴパワーは確かめずに進みます（設定でオフ）。");
            }

            PlayAfterMealRoute(cancellationToken);
            _log($"タマゴパワーがつきました（{S.EggPowerMinutes:0.#} 分続きます）。");
        }

        private void PlayAfterMealRoute(CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(S.AfterMealRoute))
            {
                return;
            }

            MovementRoute afterMeal = _settings.Navigation.FindRoute(S.AfterMealRoute)
                ?? throw new HatchStopException($"キャラクター移動にルート「{S.AfterMealRoute}」がありません。");
            Confirm($"ルート「{afterMeal.Name}」でレストランと町を出る", cancellationToken);
            CreateNavigationRunner().PlayRoute(afterMeal, cancellationToken);
        }

        /// <summary>A を押してレストランのメニューが出るのを待つ。出たら true、時間内に出なければ false。</summary>
        private bool WaitRestaurantMenu(CancellationToken cancellationToken)
        {
            _log("店員の会話を送り、メニューが出るまで A を押します。");
            var clock = Stopwatch.StartNew();
            while (Analyze(cancellationToken).Screen != GameScreen.RestaurantMenu)
            {
                if (clock.Elapsed.TotalSeconds > S.RestaurantMenuTimeoutSeconds)
                {
                    return false;
                }

                // 店のドアから入ると話しかけなくても会話が始まり、A を 1 回送るとメニューが出る。
                // 会話が始まっていなければ、店員の前で A を押すと話しかけになる。
                Press(SwitchButton.A, 700, "会話を送る / 話しかける", cancellationToken);
            }

            return true;
        }

        /// <summary>
        /// レストランのメニューで料理を選ぶ。料理名が設定されていれば、カーソルを上から順に動かして
        /// 右のページの料理名を読み、一致したところで止める（食事パワーに「タマゴパワー」があるかもログに出す）。
        /// </summary>
        private void SelectDish(CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(S.DishName))
            {
                SelectCursorItem(GameScreen.RestaurantMenu, S.DishIndex, "料理", cancellationToken);
                return;
            }

            RequireOcr("料理名を読む");
            for (int index = 0; index < RestaurantDishCount; index++)
            {
                SelectCursorItem(GameScreen.RestaurantMenu, index, "料理", cancellationToken);
                Sleep(S.CursorWaitMilliseconds, cancellationToken);
                using Mat frame = CaptureBase(cancellationToken);
                string title = ReadText(frame, DishTitleArea);
                if (!PokemonNameMatcher.Matches(title, S.DishName))
                {
                    _log($"  {index + 1} 番目: {PokemonNameMatcher.Display(title)}");
                    continue;
                }

                string powers = ReadText(frame, DishPowerArea);
                bool hasEggPower = PokemonNameMatcher.Matches(powers, "タマゴパワー");
                _log($"「{title}」を選びました（食事パワー: {PokemonNameMatcher.Display(powers)}）" + (hasEggPower ? "" : "。タマゴパワーが見当たりません"));
                return;
            }

            throw new HatchStepException($"メニューに「{S.DishName}」がありません。ベイクタウンのレストランか、料理の名前を確認してください。");
        }

        // ------------------------------------------------------------------
        // 3. ピクニックを始める
        // ------------------------------------------------------------------

        private void StartPicnic(CancellationToken cancellationToken)
        {
            RequireAnalyzer("メニュー・ピクニック画面");
            if (Analyze(cancellationToken).Screen == GameScreen.Picnic)
            {
                _log("もうピクニック画面です。");
                return;
            }

            const int WalkAgainLimit = 2;
            for (int walkedAgain = 0; ; walkedAgain++)
            {
                OpenMainMenu(cancellationToken);
                SelectCursorItem(GameScreen.MainMenu, S.MenuPicnicIndex, "メニュー", cancellationToken);
                Press(SwitchButton.A, S.ButtonWaitMilliseconds, "ピクニックを選ぶ", cancellationToken);
                try
                {
                    WaitScreen(screen => screen == GameScreen.Picnic, TimeSpan.FromSeconds(S.PicnicStartTimeoutSeconds),
                        "ピクニック画面になりません。ピクニックができる場所か確認してください。", cancellationToken);
                    break;
                }
                catch (HatchStepException exception) when (exception is not HatchStopException && walkedAgain < WalkAgainLimit && !string.IsNullOrWhiteSpace(S.TownToPicnicRoute))
                {
                    _log($"ピクニックを始められない場所です。町へ飛んで、ピクニックの場所へ歩き直します（{walkedAgain + 1}/{WalkAgainLimit} 回目。食事はしません）。");
                    RecoverToField(cancellationToken);
                    LogCurrentPlace(cancellationToken);
                    FlyToTownStart(CreateNavigationRunner(), cancellationToken);
                    WalkToPicnicFromTown(cancellationToken);
                }
            }

            _atBasket = false;
            _atHatchSpot = false;
            _log("ピクニックを始めました。");
        }

        /// <summary>ポケモンセンターの前から、レストランに寄らずにピクニックの場所まで歩く（TownToPicnicRoute が要る）。</summary>
        private void WalkToPicnicFromTown(CancellationToken cancellationToken)
        {
            MovementRoute direct = _settings.Navigation.FindRoute(S.TownToPicnicRoute)
                ?? throw new HatchStopException($"キャラクター移動にルート「{S.TownToPicnicRoute}」がありません。");
            if (!_atTownStart)
            {
                FlyToTownStart(CreateNavigationRunner(), cancellationToken);
            }

            Confirm($"ルート「{direct.Name}」でピクニックの場所へ歩く", cancellationToken);
            _atTownStart = false;
            CreateNavigationRunner().PlayRoute(direct, cancellationToken);
        }

        /// <summary>マップで今いる場所を調べてログに残す（後で原因を見るため。分からなくても続ける）。</summary>
        private void LogCurrentPlace(CancellationToken cancellationToken)
        {
            try
            {
                var here = CreateNavigationRunner().LocatePlayer(cancellationToken);
                _log(here is null ? "今の場所は分かりませんでした。" : $"今の場所: {here.Value.Area ?? "エリア不明"}（地図画像の {here.Value.Position.X:F0}, {here.Value.Position.Y:F0}）");
            }
            catch (NavigationException exception)
            {
                _log($"今の場所を調べられませんでした（{exception.Message}）。");
            }

            if (Analyze(cancellationToken).Screen == GameScreen.Map)
            {
                Press(SwitchButton.B, 800, "マップを閉じる", cancellationToken);
            }
        }

        // ------------------------------------------------------------------
        // 4. タマゴができるのを待つ
        // ------------------------------------------------------------------

        private void WaitEggGeneration(CancellationToken cancellationToken)
        {
            RequireAnalyzer("ピクニック画面");
            // タマゴパワーが続く間（既定 30 分）、間隔（既定 5 分）ごとにバスケットを確かめる。
            DateTimeOffset started = EggPowerStartedAt ?? DateTimeOffset.UtcNow;
            if (EggPowerStartedAt is null)
            {
                _log("タマゴパワーがついた時刻が分からないので、今から数えます。");
            }

            DateTimeOffset end = started + TimeSpan.FromMinutes(S.EggPowerMinutes);
            var interval = TimeSpan.FromMinutes(Math.Max(0.1, S.EggWaitMinutes));
            int cycle = 0;
            int emptyStreak = 0;
            do
            {
                cycle++;
                EnsurePicnic("待つ前", cancellationToken);
                TimeSpan remaining = end - DateTimeOffset.UtcNow;
                TimeSpan wait = remaining < interval ? (remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero) : interval;
                _log($"[{cycle} 回目] {wait.TotalMinutes:0.#} 分待ってからバスケットを確かめます（タマゴパワーの残り {Math.Max(0, remaining.TotalMinutes):0.#} 分）。");
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed < wait)
                {
                    Sleep((int)Math.Min(5000, Math.Max(0, (wait - clock.Elapsed).TotalMilliseconds)), cancellationToken);
                    EnsurePicnic("待っている間", cancellationToken);
                }

                // タマゴがあれば受け取り、「まだ 中には 何も 入っていないようだ」が出るまでバスケットを確かめ直す。
                int receivedNow = 0;
                BasketResult result = BasketResult.Done;
                for (int look = 0; look < 10; look++)
                {
                    (int received, result) = CollectBasketOrReposition(receivedNow > 0, cancellationToken);
                    receivedNow += received;
                    EggsReceived += received;
                    _eggsThisPower += received;
                    if (result == BasketResult.Empty || received == 0)
                    {
                        break;
                    }

                    _log($"タマゴを {received} 個受け取りました。空の表示が出るまで、もう一度バスケットを確かめます。");
                }

                _log(receivedNow > 0
                    ? $"[{cycle} 回目] タマゴを {receivedNow} 個受け取りました（この実行で {EggsReceived} 個）。"
                    : $"[{cycle} 回目] バスケットはまだ空でした。");

                emptyStreak = receivedNow == 0 && result == BasketResult.Empty ? emptyStreak + 1 : 0;
                if (S.EmptyBasketWarnCycles > 0 && emptyStreak == S.EmptyBasketWarnCycles)
                {
                    // 「何も 入っていない」が出ているのでバスケットの前には立てている。親の組み合わせなど、ほかの理由かもしれないので知らせる（止めはしない）。
                    string reason = $"バスケットが {emptyStreak} 回続けて空でした（空の会話は出たので、立つ位置は合っています）。タマゴができない組み合わせや、タマゴパワーが付いていないことも考えられます。";
                    _log(reason);
                    Warn(reason);
                }
            }
            while (DateTimeOffset.UtcNow < end && !IsPauseRequested);

            if (_ocr is { IsAvailable: true } && _eggsThisPower == 0 && !IsPauseRequested)
            {
                // 受け取ったタマゴが 0 個なら、孵化の準備でボックスを全部探しても無駄なので、ここで止めて知らせる。
                throw new HatchStopException("タマゴパワーが続いた間に、バスケットからタマゴを 1 個も受け取れませんでした。ボックスは探さずに止めます。親の組み合わせ、タマゴパワー、バスケットの前へ歩くルートを確認してください。");
            }

            _log($"{(DateTimeOffset.UtcNow < end ? "切りかえを頼まれた" : "タマゴパワーが切れた")}ので、バスケットの確認を終わります（{cycle} 回確かめました）。");
            EnsurePicnic("受け取った後", cancellationToken);
        }

        /// <summary>ピクニックの中でバスケットの前まで歩いた後か（同じピクニックの間は、2 回目からは歩かない）。</summary>
        private bool _atBasket;

        /// <summary>
        /// バスケットの前で A を押して中を確かめる。空なら「（名前）は バスケットの中を のぞきこんだ！」→
        /// 「まだ 中には 何も 入っていないようだ」と出る（選択肢は無い）。会話の文字を読み、空なら A で閉じて終わる。
        /// タマゴが入っていれば「タマゴを 引きとりますか？」と「はい / いいえ」が出るので、A（はい）で受け取る。
        /// 会話が終わった（文字が消えた）ら A を押すのをやめる（押し続けるとまたバスケットを調べてしまう）。
        /// </summary>
        /// <summary>バスケットから受け取ったタマゴの数（この実行の間）。</summary>
        public int EggsReceived { get; private set; }


        /// <summary>このタマゴパワーの間にバスケットから受け取ったタマゴの数。</summary>
        private int _eggsThisPower;

        private enum BasketResult
        {
            /// <summary>「何も 入っていない」が出た（バスケットは開いた）。</summary>
            Empty,

            /// <summary>バスケットの会話が出て終わった（タマゴを受け取った、または文字が読めない）。</summary>
            Done,

            /// <summary>A を押してもバスケットの会話が一度も出なかった（立つ位置や向きがずれている）。</summary>
            NotOpened,
        }

        /// <summary>
        /// バスケットを確かめる。開かなかったら、少しずつ向きを変えて押し直し、それでもだめならピクニックを開き直して
        /// バスケットの前まで歩き直す（タマゴパワーの残り時間を待って無駄にしないため）。
        /// </summary>
        private (int Received, BasketResult Result) CollectBasketOrReposition(bool afterReceiving, CancellationToken cancellationToken)
        {
            var first = CollectBasket(afterReceiving, cancellationToken);
            if (first.Result != BasketResult.NotOpened)
            {
                return first;
            }

            _log("A を押してもバスケットの会話が出ません（開いていません）。立つ位置か向きがずれたかもしれないので、少し向きを変えて押し直します。");
            (byte X, byte Y, string Name)[] directions = { (0x80, 0x00, "上"), (0x00, 0x80, "左"), (0xFF, 0x80, "右"), (0x80, 0xFF, "下") };
            foreach (var (x, y, name) in directions)
            {
                EnsurePicnic("バスケットを探す間", cancellationToken);
                try
                {
                    _controller.SendAutomaticReport(0, leftX: x, leftY: y, rightX: 0x80, rightY: 0x80);
                    Sleep(Math.Max(30, S.BasketNudgeMilliseconds), cancellationToken);
                }
                finally
                {
                    _controller.ReleaseAutomaticInputs();
                }

                Sleep(300, cancellationToken);
                _log($"{name}へ少し向きを変えました。");
                var nudged = CollectBasket(afterReceiving, cancellationToken);
                if (nudged.Result != BasketResult.NotOpened)
                {
                    return nudged;
                }
            }

            _log("向きを変えても開かないので、ピクニックを開き直して、バスケットの前まで歩き直します。");
            QuitPicnicIfOpen(cancellationToken);
            StartPicnic(cancellationToken);
            var again = CollectBasket(afterReceiving, cancellationToken);
            if (again.Result != BasketResult.NotOpened)
            {
                return again;
            }

            // 始めた場所がずれていると、その場で何度やり直しても届かないので、町からやり直す。
            throw new HatchRestartException($"ピクニックを開き直して歩き直しても、バスケットが開きません。ルート「{S.BasketRoute}」がバスケットの前まで届いているか確認してください。");
        }

        /// <summary>バスケットの会話の文か（操作の案内「…をもどす」「…をやめる」などは含めない）。</summary>
        private static bool IsBasketText(string text) =>
            text.Contains("バスケット", StringComparison.Ordinal) || text.Contains("のぞきこ", StringComparison.Ordinal) ||
            text.Contains("入って", StringComparison.Ordinal) || text.Contains("何も", StringComparison.Ordinal) ||
            text.Contains("タマゴ", StringComparison.Ordinal) || text.Contains("中には", StringComparison.Ordinal) ||
            BasketReceivedPattern.IsMatch(text.Normalize(System.Text.NormalizationForm.FormKC));

        /// <summary>ピクニックの画面に出ている操作の案内か。</summary>
        private static bool IsControlHint(string text) =>
            !IsBasketText(text) && (text.Contains("もどす", StringComparison.Ordinal) || text.Contains("やめる", StringComparison.Ordinal));

        private (int Received, BasketResult Result) CollectBasket(bool afterReceiving, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(S.BasketRoute) && !_atBasket)
            {
                MovementRoute route = _settings.Navigation.FindRoute(S.BasketRoute)
                    ?? throw new HatchStopException($"キャラクター移動にルート「{S.BasketRoute}」がありません。");
                Confirm($"ルート「{route.Name}」でテーブルを回り込んでバスケットの前へ歩く", cancellationToken);
                CreateNavigationRunner().PlayRoute(route, cancellationToken);
                _atBasket = true;
            }
            else if (string.IsNullOrWhiteSpace(S.BasketRoute))
            {
                _log("バスケットの前へ歩くルートが無いので、今の場所で A を押します（ピクニックを始めた位置からはバスケットがテーブルの反対側にあるので、ルートを記録してください）。");
            }

            _log("バスケットを調べます。");
            bool readable = _ocr is { IsAvailable: true };
            bool sawBasket = false;
            bool finished = false;
            bool loggedHint = false;
            int pressesWithoutBasket = 0;
            int received = 0;
            string lastCounted = string.Empty;
            for (int i = 0; i < S.BasketAPresses; i++)
            {
                Press(SwitchButton.A, 800, $"バスケットを調べる / 会話を送る（{i + 1}/{S.BasketAPresses}）", cancellationToken);
                if (!readable)
                {
                    continue;
                }

                string dialog = ReadDialog(cancellationToken);
                if (!sawBasket && !IsBasketText(dialog))
                {
                    // まだバスケットの会話が出ていない。操作の案内などは会話とみなさない。
                    if (dialog.Length > 0 && !loggedHint)
                    {
                        _log($"  バスケットの会話ではない文字なので数えません: {dialog}");
                        loggedHint = true;
                    }

                    if (++pressesWithoutBasket >= Math.Max(1, S.BasketOpenChecks))
                    {
                        _log($"  A を {pressesWithoutBasket} 回押しても、バスケットの会話が出ませんでした。");
                        return (received, BasketResult.NotOpened);
                    }

                    continue;
                }

                if (dialog.Length == 0 || IsControlHint(dialog))
                {
                    _log("バスケットの会話が終わりました。");
                    finished = true;
                    break;
                }

                sawBasket = true;
                _log($"  会話: {dialog}");
                string normalized = dialog.Normalize(System.Text.NormalizationForm.FormKC);
                // 1 個ごとに「入っていた」「引きとりますか？」（はい で受け取る）「引きとりました」と出るので、
                // 数えるのは「引きとりました」の時だけ（同じ文が続けて読めたときは 1 回だけ）。
                if (BasketReceivedPattern.IsMatch(normalized))
                {
                    if (normalized != lastCounted)
                    {
                        var count = System.Text.RegularExpressions.Regex.Match(normalized, @"(\d+)\s*個");
                        int eggs = count.Success && int.TryParse(count.Groups[1].Value, out int n) && n > 0 ? n : 1;
                        received += eggs;
                        lastCounted = normalized;
                        _log($"  タマゴを受け取りました（このバスケットで {received} 個）。");
                    }

                    continue;
                }

                lastCounted = string.Empty;
                if (dialog.Contains("何も", StringComparison.Ordinal) || dialog.Contains("入っていない", StringComparison.Ordinal))
                {
                    _log(afterReceiving || received > 0 ? "バスケットは空になりました。" : "バスケットの中は空でした。");
                    Press(SwitchButton.A, 800, "会話を閉じる", cancellationToken);
                    return (received, BasketResult.Empty);
                }
            }

            if (!finished)
            {
                FinishDialog(cancellationToken);
            }

            return (received, BasketResult.Done);
        }

        /// <summary>タマゴを受け取った後の文（「引きとりました」など）。</summary>
        private static readonly System.Text.RegularExpressions.Regex BasketReceivedPattern =
            new(@"(引き?と|引き?取|受け?と|受け?取)(りました|った)");

        private void EnsurePicnic(string when, CancellationToken cancellationToken)
        {
            // 一瞬の判定ずれで止まらないよう、3 回続けてピクニック以外のときだけ失敗にする。
            for (int i = 0; i < 3; i++)
            {
                if (Analyze(cancellationToken).Screen == GameScreen.Picnic)
                {
                    return;
                }

                Sleep(400, cancellationToken);
            }

            throw new HatchStepException($"{when}にピクニック画面を見失いました。");
        }

        // ------------------------------------------------------------------
        // 5. 手持ちを整理する（親をボックスへ戻す）
        // ------------------------------------------------------------------

        /// <summary>
        /// 孵化用のポケモンが設定されていれば、孵化用のポケモンを親1と入れかえ（親1は孵化用のポケモンがいたマスへ）、
        /// 残りの手持ちも同じボックスへ預ける。設定されていなければ、親を戻すボックスへ親を戻す。
        /// </summary>
        private void SetupParty(CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(HatcherName))
            {
                ReturnParentsToBox(cancellationToken);
                return;
            }

            EnsureHatcherInParty(true, cancellationToken);
        }

        private void ReturnParentsToBox(CancellationToken cancellationToken)
        {
            RequireOcr("手持ちの親を名前で確かめる");
            OpenBox(cancellationToken);
            var parents = new[]
            {
                (Label: "親1", Selection: Egg.Parent1, Slot: S.Parent1PartySlot - 1),
                (Label: "親2", Selection: Egg.Parent2, Slot: S.Parent2PartySlot - 1)
            };
            foreach (var parent in parents)
            {
                (string nickname, string species) = ReadSelectedName(BoxPosition.PartySlot(parent.Slot), cancellationToken);
                if (!IsName(nickname, species, parent.Selection.PokemonName))
                {
                    _log($"手持ち{parent.Slot + 1}は{parent.Label}「{parent.Selection.PokemonName}」ではありません（{PokemonNameMatcher.Display(nickname)}）。戻さずに進みます。");
                    continue;
                }

                int box = S.ParentReturnBox > 0 ? S.ParentReturnBox - 1 : parent.Selection.BoxIndex;
                if (box < 0)
                {
                    box = _foundParentBoxes.GetValueOrDefault(parent.Label, -1);
                }

                if (box < 0 || box >= BoxCount)
                {
                    throw new HatchStopException($"{parent.Label}を戻すボックスが決まっていません。孵化メニューで親のボックスを選ぶか、戻すボックスを設定してください。");
                }

                GoToBox(box, cancellationToken);
                BoxPosition empty = VerifiedEmptyCell(cancellationToken);
                if (!empty.IsValid)
                {
                    throw new HatchStopException($"{BoxName(box)}に空きがないため、{parent.Label}を戻せません。");
                }

                _log($"{parent.Label}「{parent.Selection.PokemonName}」を{BoxName(box)}の{empty}へ戻します。");
                MovePokemon(BoxPosition.PartySlot(parent.Slot), empty, cancellationToken);
            }

            _log("手持ちを整理しました。");
        }

        // ------------------------------------------------------------------
        // 6. 孵化の準備 / 9. タマゴの補充
        // ------------------------------------------------------------------

        /// <summary>
        /// 孵化用のポケモン（名前と特性が設定と一致するもの）を手持ちに入れる。
        /// 手持ちにいなければ、設定のボックス（無ければ全部のボックスを R で順に）から探し、手持ちの親1と入れかえる
        /// （親1は孵化用のポケモンがいたマスへ入る）。そのあと残りの手持ちを同じボックスへ預ける。
        /// arrangeParty が true なら、孵化用のポケモンが初めから手持ちにいても、ほかの手持ちを預ける。
        /// 名前が一致しても特性が違うポケモン（ほのおのからだでないもの）は選ばない。
        /// </summary>
        private void EnsureHatcherInParty(bool arrangeParty, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(HatcherName))
            {
                _log("孵化用のポケモンが設定されていないので、手持ちに加えずに進みます。");
                return;
            }

            RequireOcr("孵化用のポケモンの名前と特性を読む");
            OpenBox(cancellationToken);
            string description = $"孵化用のポケモン「{HatcherName}」（特性: {S.HatcherAbility}）";
            int inParty = FindHatcherInParty(cancellationToken);
            if (inParty >= 0)
            {
                _log($"{description}は手持ち{inParty + 1}にいます。");
                if (arrangeParty)
                {
                    if (HatcherBoxIndex >= 0)
                    {
                        GoToBox(HatcherBoxIndex, cancellationToken);
                    }

                    DepositPartyExcept(new HashSet<int> { inParty }, cancellationToken, keepEggs: true);
                    VerifyHatcherInParty(cancellationToken);
                }

                return;
            }

            // 親1のいる位置と入れかえる。親1が見つからなければ、親1を入れる手持ちの位置を使う。
            int slot = string.IsNullOrWhiteSpace(Egg.Parent1.PokemonName)
                ? -1
                : FindInParty(Egg.Parent1.PokemonName, new HashSet<int>(), cancellationToken);
            if (slot < 0)
            {
                slot = S.Parent1PartySlot - 1;
                _log($"手持ちに親1「{Egg.Parent1.PokemonName}」が見つからないので、手持ち{slot + 1}と入れかえます。");
            }

            // 孵化メニューでボックスを指定していればそのボックスを、指定が無ければ今のボックスから R で全部のボックスを探す。
            bool found = false;
            int searchedBox = -1;
            if (HatcherBoxIndex >= 0)
            {
                searchedBox = HatcherBoxIndex;
                GoToBox(searchedBox, cancellationToken);
                found = TryMoveHatcherFromCurrentBox(BoxName(searchedBox), slot, cancellationToken);
                if (!found && !S.SearchAllBoxes)
                {
                    throw new HatchStopException(
                        $"{description}が{BoxName(searchedBox)}に見つかりません。ほかのボックスも探すときは「全部のボックスを探す」をオンにしてください。");
                }
            }

            if (!found)
            {
                _log($"{description}を、今のボックスから R で順に探します。");
                for (int i = 0; i < BoxCount && !found; i++)
                {
                    if (i > 0)
                    {
                        Press(SwitchButton.R, 700, "次のボックスへ", cancellationToken);
                    }

                    MoveCursorForBoxName(cancellationToken);
                    using Mat frame = CaptureBase(cancellationToken);
                    (string text, int index) = ReadBoxName(frame);
                    string label = index >= 0 ? BoxName(index) : $"ボックス「{PokemonNameMatcher.Display(text)}」";
                    if (index >= 0 && index == searchedBox)
                    {
                        _log($"{label}はもう探したので次へ進みます。");
                        continue;
                    }

                    found = TryMoveHatcherFromCurrentBox(label, slot, cancellationToken);
                }
            }

            if (!found)
            {
                throw new HatchStopException($"{description}が見つかりません。名前・特性・ボックスの設定を確認してください。");
            }

            // 残りの手持ちは、親1を入れかえたのと同じボックスへ預ける（空きが無ければ次のボックスへ）。
            DepositPartyExcept(new HashSet<int> { slot }, cancellationToken, keepEggs: true);
            VerifyHatcherInParty(cancellationToken);
        }

        /// <summary>
        /// 手持ちの keep 以外の位置にいるポケモンを、今のボックスの空いているマスへ預ける。空きが無ければ R で次のボックスへ進む。
        /// 手持ちは抜けたところが上に詰まるので、下の位置から順に預ける。預けた数を返す。
        /// </summary>
        /// <param name="avoidReserved">
        /// true なら、親・孵化用のポケモンのボックス（孵化メニューで選んだボックス）には預けない（孵化用のポケモンだけはそのボックスへ戻す）。
        /// 親のボックスが満杯に近いとき、親の場所をほかのポケモンでふさがないため。
        /// </param>
        private int DepositPartyExcept(ISet<int> keep, CancellationToken cancellationToken, bool keepEggs = false, bool avoidReserved = false)
        {
            int deposited = 0;
            int boxesTried = 0;
            for (int slot = BoxScreenVision.PartyCount - 1; slot >= 0; slot--)
            {
                if (keep.Contains(slot))
                {
                    continue;
                }

                BoxPosition position = BoxPosition.PartySlot(slot);
                MoveCursor(position, cancellationToken);
                string name;
                bool maybeHatcher;
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    if (!BoxScreenVision.IsOccupied(frame, position))
                    {
                        continue;
                    }

                    (string nickname, string species) = ReadNames(frame);
                    if (!HasName(nickname, species))
                    {
                        // 空のマスがポケモンありと判定されることがある。右上に名前が出なければ空とみなす。
                        _log($"手持ち{slot + 1}は名前が出ないので、空とみなします。");
                        continue;
                    }

                    name = PokemonNameMatcher.Display(string.IsNullOrWhiteSpace(species) ? nickname : species);
                    maybeHatcher = !string.IsNullOrWhiteSpace(HatcherName) && IsName(nickname, species, HatcherName);
                    if (keepEggs && IsName(nickname, species, EggName))
                    {
                        // バスケットで受け取ったタマゴは、手持ちに空きがあれば手持ちに入る。孵化に使うので手持ちに残す。
                        _log($"手持ち{slot + 1}はタマゴなので、手持ちに残します。");
                        continue;
                    }
                }

                BoxPosition empty = BoxPosition.None;
                if (avoidReserved && HatcherBoxIndex >= 0 && maybeHatcher && IsHatcherAt(position, cancellationToken))
                {
                    // 孵化用のポケモンは、孵化メニューで選んだボックスへ戻す。
                    GoToBox(HatcherBoxIndex, cancellationToken);
                    empty = VerifiedEmptyCell(cancellationToken);
                    if (!empty.IsValid)
                    {
                        _log($"{BoxName(HatcherBoxIndex)}に空きがないので、孵化用のポケモンはほかのボックスへ預けます。");
                    }
                }

                if (!empty.IsValid)
                {
                    empty = DepositCell(avoidReserved, ref boxesTried, cancellationToken);
                }

                _log($"手持ち{slot + 1}の「{name}」をボックスの{empty}へ預けます。");
                MovePokemon(position, empty, cancellationToken);
                deposited++;
            }

            if (deposited > 0)
            {
                _log($"手持ちを {deposited} 匹預けました。");
            }

            return deposited;
        }

        /// <summary>手持ちから孵化用のポケモン（名前と特性が一致）を探す。いなければ -1。</summary>
        private int FindHatcherInParty(CancellationToken cancellationToken)
        {
            for (int slot = 0; slot < BoxScreenVision.PartyCount; slot++)
            {
                BoxPosition position = BoxPosition.PartySlot(slot);
                MoveCursor(position, cancellationToken);
                if (IsOccupiedAt(position, cancellationToken) && IsHatcherAt(position, cancellationToken))
                {
                    return slot;
                }
            }

            return -1;
        }

        private void VerifyHatcherInParty(CancellationToken cancellationToken)
        {
            int at = FindHatcherInParty(cancellationToken);
            if (at < 0)
            {
                throw new HatchStopException($"手持ちに孵化用のポケモン「{HatcherName}」を入れられませんでした。");
            }

            _log($"孵化用のポケモン「{HatcherName}」は手持ち{at + 1}にいます。");
        }

        private bool TryMoveHatcherFromCurrentBox(string boxLabel, int slot, CancellationToken cancellationToken)
        {
            List<BoxPosition> cells = OccupiedCells(cancellationToken);
            if (cells.Count == 0)
            {
                _log($"{boxLabel}は空なので次へ進みます。");
                return false;
            }

            foreach (BoxPosition cell in cells)
            {
                (string nickname, string species) = ReadSelectedName(cell, cancellationToken);
                if (!IsName(nickname, species, HatcherName))
                {
                    continue;
                }

                string ability = ReadAbility(cancellationToken);
                if (!PokemonNameMatcher.Matches(ability, S.HatcherAbility))
                {
                    _log($"  {boxLabel}の{cell}: 「{HatcherName}」ですが特性が「{PokemonNameMatcher.Display(ability)}」なので選びません。");
                    continue;
                }

                _log($"孵化用のポケモン「{HatcherName}」（特性: {ability}）を{boxLabel}の{cell}で見つけました。");
                _log($"手持ち{slot + 1}の親1は、{boxLabel}の{cell}へ入れかわります。");
                MovePokemon(cell, BoxPosition.PartySlot(slot), cancellationToken);
                return true;
            }

            _log($"{boxLabel}に孵化用のポケモンはいませんでした。");
            return false;
        }

        /// <summary>position のポケモンが孵化用のポケモン（名前と特性が一致）か。</summary>
        private bool IsHatcherAt(BoxPosition position, CancellationToken cancellationToken)
        {
            (string nickname, string species) = ReadSelectedName(position, cancellationToken);
            if (!IsName(nickname, species, HatcherName))
            {
                return false;
            }

            string ability = ReadAbility(cancellationToken);
            bool matches = PokemonNameMatcher.Matches(ability, S.HatcherAbility);
            if (!matches)
            {
                _log($"  {position}: 「{HatcherName}」ですが特性が「{PokemonNameMatcher.Display(ability)}」です。");
            }

            return matches;
        }

        private bool IsOccupiedAt(BoxPosition position, CancellationToken cancellationToken)
        {
            using Mat frame = CaptureBase(cancellationToken);
            return BoxScreenVision.IsOccupied(frame, position);
        }

        /// <summary>
        /// 選んでいるポケモンの特性を読む。右の欄に「とくせい」が出ていない（ジャッジやポケモンの絵の表示）ときは、
        /// ＋で表示を切りかえてから読む（＋でジャッジ → ポケモンの絵 → ステータス（とくせいが出る）の順に回る。X はモード切りかえなので使わない）。
        /// </summary>
        private string ReadAbility(CancellationToken cancellationToken)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    string label = ReadText(frame, BoxScreenVision.AbilityLabelArea);
                    if (PokemonNameMatcher.Matches(label, "とくせい"))
                    {
                        return ReadText(frame, BoxScreenVision.AbilityArea);
                    }
                }

                if (attempt < 3)
                {
                    Press(SwitchButton.Plus, S.ButtonWaitMilliseconds, "右の欄の表示を切りかえる（特性を出す）", cancellationToken);
                }
            }

            throw new HatchStopException("ボックスの右の欄に特性（とくせい）が出ません。＋でステータスの表示にしてください。");
        }

        /// <summary>タマゴのボックス（設定のボックス）から何個目のボックスまでタマゴを使い切ったか。次はそこから探す。</summary>
        private int _eggBoxOffset;

        /// <summary>
        /// バスケットで受け取ったタマゴが入るボックス（親を手持ちに加えた時に最後に開いていたボックス）。分からなければ -1。
        /// 手持ちがいっぱいのとき、タマゴは設定のボックスではなく、最後に開いていたボックスの空きから入る。
        /// </summary>
        private int _eggLandingBox = -1;

        private int EggStartBox =>
            _eggLandingBox >= 0 && _eggLandingBox < BoxCount ? _eggLandingBox
            : Egg.EggLandingBoxIndex >= 0 && Egg.EggLandingBoxIndex < BoxCount ? Egg.EggLandingBoxIndex
            : S.EggBox - 1;

        /// <summary>
        /// 手持ちのタマゴを入れる位置（設定の位置から下）を確かめ、空いているところと、孵ったポケモンがいるところに、
        /// ボックスのタマゴを入れる。孵ったポケモンとは入れかえになる（孵ったポケモンはタマゴがいたマスへ入る）。
        /// タマゴは設定のボックスから探し、無くなったら R で次のボックスへ進む。手持ちのタマゴの数を返す（0 ならタマゴが無い）。
        /// </summary>
        private int MoveEggsToParty(CancellationToken cancellationToken)
        {
            RequireOcr("タマゴを名前で確かめる");
            OpenBox(cancellationToken);

            int first = S.EggFirstPartySlot - 1;
            int eggsInParty = 0;
            var targets = new List<int>();
            for (int slot = first; slot < BoxScreenVision.PartyCount; slot++)
            {
                BoxPosition position = BoxPosition.PartySlot(slot);
                MoveCursor(position, cancellationToken);
                using Mat frame = CaptureBase(cancellationToken);
                if (!BoxScreenVision.IsOccupied(frame, position))
                {
                    targets.Add(slot);
                    continue;
                }

                (string nickname, string species) = ReadNames(frame);
                if (!HasName(nickname, species))
                {
                    // 空のマスがポケモンありと判定されることがある。名前が出なければ空とみなす。
                    targets.Add(slot);
                    continue;
                }

                if (IsName(nickname, species, EggName))
                {
                    eggsInParty++;
                }
                else
                {
                    _log($"手持ち{slot + 1}の「{PokemonNameMatcher.Display(nickname)}」をボックスのタマゴと入れかえます。");
                    targets.Add(slot);
                }
            }

            int wanted = Math.Min(S.EggsPerBatch - eggsInParty, targets.Count);
            _log($"手持ちのタマゴは {eggsInParty} 個です。" + (wanted > 0 ? $"ボックスからあと {wanted} 個入れます。" : ""));
            int moved = 0;
            if (wanted > 0)
            {
                for (int offset = _eggBoxOffset; offset < BoxCount && moved < wanted; offset++)
                {
                    int box = (EggStartBox + offset) % BoxCount;
                    if (offset == _eggBoxOffset)
                    {
                        GoToBox(box, cancellationToken);
                    }
                    else
                    {
                        Press(SwitchButton.R, 700, "次のボックスへ", cancellationToken);
                    }

                    int movedHere = 0;
                    foreach (BoxPosition cell in OccupiedCells(cancellationToken))
                    {
                        if (moved >= wanted)
                        {
                            break;
                        }

                        (string nickname, string species) = ReadSelectedName(cell, cancellationToken);
                        if (!IsName(nickname, species, EggName))
                        {
                            continue;
                        }

                        int slot = targets[moved];
                        _log($"{BoxName(box)}のタマゴ（{cell}）を手持ち{slot + 1}へ移します。");
                        MovePokemon(cell, BoxPosition.PartySlot(slot), cancellationToken);
                        moved++;
                        movedHere++;
                    }

                    if (moved < wanted)
                    {
                        _log($"{BoxName(box)}のタマゴは{(movedHere > 0 ? "使い切りました" : "ありません")}。");
                        _eggBoxOffset = offset + 1;
                    }
                    else
                    {
                        _eggBoxOffset = offset;
                    }
                }
            }

            EggsInParty = eggsInParty + moved;
            if (EggsInParty > 0)
            {
                RecordEggSlots(cancellationToken);
                CloseToField(cancellationToken);
            }

            return EggsInParty;
        }

        // ------------------------------------------------------------------
        // 7. 孵化（走り回る）
        // ------------------------------------------------------------------

        /// <summary>ピクニックの後に、走り回る場所へ歩いた後か（タマゴの補充はボックスの中だけなので、続けて同じ場所で走る）。</summary>
        private bool _atHatchSpot;

        /// <summary>
        /// ピクニックの場所から走り回る場所へ移動する。歩くルートがあれば歩き、町に着けなかったと分かった時だけそらをとぶで町へ飛ぶ。
        /// 歩くルートが無い（または必ず飛ぶ設定の）ときは、そらをとぶで町へ飛んでから HatchRoute を歩く。
        /// </summary>
        private void GoToHatchSpot(CancellationToken cancellationToken)
        {
            if (_flewForHatch)
            {
                // 止まった時のやり直しで、もうそらをとぶで町（ポケモンセンターの前）へ来ている。
                _flewForHatch = false;
                PlayHatchRouteFromTown(cancellationToken);
                return;
            }

            if (!S.AlwaysFlyBeforeHatch && !string.IsNullOrWhiteSpace(S.WalkToHatchRoute))
            {
                _atTownStart = false;
                MovementRoute walk = _settings.Navigation.FindRoute(S.WalkToHatchRoute)
                    ?? throw new HatchStopException($"キャラクター移動にルート「{S.WalkToHatchRoute}」がありません。");
                Confirm($"ルート「{walk.Name}」でピクニックの場所から走り回る場所へ歩く", cancellationToken);
                _log($"ルート「{walk.Name}」で走り回る場所へ歩きます。");
                bool walked;
                try
                {
                    CreateNavigationRunner().PlayRoute(walk, cancellationToken);
                    walked = true;
                }
                catch (NavigationException exception)
                {
                    // ルートの最後に大通りの画面のチェックポイント（WaitImage）を入れておくと、着けなかった時にここへ来る。
                    _log($"歩くルートの途中で画面が合いませんでした（{exception.Message}）。");
                    _controller.ReleaseAutomaticInputs();
                    walked = false;
                }

                if (walked && ArrivedAfterWalk(cancellationToken))
                {
                    return;
                }

                _log("町に着けなかったので、そらをとぶで町へ移動してから歩きます。");
            }
            else
            {
                // ピクニックを終わった時の向きでルートの行き先が変わるので、そらをとぶで町（ポケモンセンターの前）へ飛んでから歩く。
                _log("走り回る前に、そらをとぶで町へ移動します。");
            }

            FlyToTownStart(CreateNavigationRunner(), cancellationToken);
            if (!string.IsNullOrWhiteSpace(S.HatchRoute))
            {
                _atTownStart = false;
                MovementRoute route = _settings.Navigation.FindRoute(S.HatchRoute)
                    ?? throw new HatchStopException($"キャラクター移動にルート「{S.HatchRoute}」がありません。");
                Confirm($"ルート「{route.Name}」で走り回る場所（ベイクタウンの中など）へ歩く", cancellationToken);
                CreateNavigationRunner().PlayRoute(route, cancellationToken);
            }
        }

        private bool ArrivedAfterWalk(CancellationToken cancellationToken) => S.ArrivalCheck switch
        {
            HatchArrivalCheck.Picnic => ArrivedByPicnicRefusal(cancellationToken),
            HatchArrivalCheck.Map => ArrivedAtTown(cancellationToken),
            HatchArrivalCheck.MapColor => ArrivedByTownColor(cancellationToken),
            _ => true
        };

        /// <summary>
        /// メニューからピクニックを選んで、町の中かを確かめる。町の中なら「この場所で ピクニックは やめておこう……」と出て始まらない（A で閉じる）。
        /// ピクニックが始まったら町の外なので、ピクニックを終わって false を返す。どちらとも分からなければ着いたとみなす。
        /// </summary>
        private bool ArrivedByPicnicRefusal(CancellationToken cancellationToken)
        {
            if (_analyzer is null)
            {
                _log("画面判定が使えないので、着いたかは確かめずに走ります。");
                return true;
            }

            Confirm("ピクニックを選んで、町の中か確かめる", cancellationToken);
            if (EscapeIfInBattle(cancellationToken))
            {
                // 戦闘になったのはルートが草むらへ外れたから。その場にいるとまた戦闘になるので、すぐにそらをとぶ（マップを開く）。
                _log("歩いた後に戦闘になっていたので、町には着いていないとみなし、逃げてすぐにそらをとぶで町へ移動します。");
                return false;
            }

            OpenMainMenu(cancellationToken);
            SelectCursorItem(GameScreen.MainMenu, S.MenuPicnicIndex, "メニュー", cancellationToken);
            Press(SwitchButton.A, S.ButtonWaitMilliseconds, "ピクニックを選ぶ（町の中か確かめる）", cancellationToken);
            var clock = Stopwatch.StartNew();
            var timeout = TimeSpan.FromSeconds(Math.Max(3, S.PicnicStartTimeoutSeconds));
            while (clock.Elapsed < timeout)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Analyze(cancellationToken).Screen == GameScreen.Picnic)
                {
                    _log("ピクニックが始まったので、町の外にいます。ピクニックを終わってから、そらをとぶで町へ移動します。");
                    QuitPicnicIfOpen(cancellationToken);
                    _atBasket = false;
                    return false;
                }

                string text = _ocr is null ? string.Empty : ReadDialog(cancellationToken);
                if (text.Contains("やめておこう", StringComparison.Ordinal) ||
                    (text.Contains("ピクニック", StringComparison.Ordinal) && text.Contains("この場所", StringComparison.Ordinal)))
                {
                    _log("「この場所で ピクニックは やめておこう」と出たので、町の中に着いています。");
                    FinishDialog(cancellationToken);
                    CloseToField(cancellationToken);
                    return true;
                }

                Sleep(300, cancellationToken);
            }

            _log("ピクニックも始まらず、「やめておこう」も読めなかったので、着いたとみなして走ります。");
            CloseToField(cancellationToken);
            return true;
        }

        /// <summary>
        /// マップを開いた直後（主人公の印が真ん中に来る）、印のまわりに町の色（建物の薄い赤）がどれだけあるかで町の中か確かめる。
        /// </summary>
        private bool ArrivedByTownColor(CancellationToken cancellationToken)
        {
            Confirm("マップを開いて、まわりが町の色か確かめる", cancellationToken);
            if (EscapeIfInBattle(cancellationToken))
            {
                _log("歩いた後に戦闘になっていたので、町には着いていないとみなし、逃げてすぐにそらをとぶで町へ移動します。");
                return false;
            }

            CreateNavigationRunner().OpenMapView(cancellationToken);
            Sleep(500, cancellationToken);
            double score;
            using (Mat frame = CaptureBase(cancellationToken))
            {
                score = TownColorScore(frame);
            }

            Press(SwitchButton.B, 800, "マップを閉じる", cancellationToken);
            bool arrived = score >= S.TownColorThreshold;
            _log($"マップの主人公のまわりの町の色 {score:F3}（しきい値 {S.TownColorThreshold:F3}）→ {(arrived ? "町の中です" : "町の外です")}。");
            return arrived;
        }

        /// <summary>1280x720 の画面の真ん中（主人公の印）のまわり、半径 22〜40px の輪の中の町の色の割合。</summary>
        public static double TownColorScore(Mat baseBgr)
        {
            const int cx = 640, cy = 360, inner = 22, outer = 40;
            var area = new Rect(cx - outer, cy - outer, outer * 2, outer * 2);
            using var region = new Mat(baseBgr, area);
            using var hsv = new Mat();
            Cv2.CvtColor(region, hsv, ColorConversionCodes.BGR2HSV);
            int total = 0, town = 0;
            for (int y = 0; y < hsv.Rows; y++)
            {
                for (int x = 0; x < hsv.Cols; x++)
                {
                    double d = Math.Sqrt(Math.Pow(x - outer, 2) + Math.Pow(y - outer, 2));
                    if (d < inner || d >= outer)
                    {
                        continue;
                    }

                    total++;
                    Vec3b p = hsv.At<Vec3b>(y, x);
                    if ((p.Item0 <= 10 || p.Item0 >= 175) && p.Item1 is >= 80 and <= 150 && p.Item2 is >= 165 and <= 225)
                    {
                        town++;
                    }
                }
            }

            return total == 0 ? 0 : town / (double)total;
        }

        /// <summary>マップを開いて現在地を調べ、町から HatchArrivalRadius 以内なら着いたとみなす。分からなければ着いたとみなす。</summary>
        private bool ArrivedAtTown(CancellationToken cancellationToken)
        {
            string town = S.TownName.Trim();
            Point2d? townPosition = town.Length == 0 ? null : NavigationRunner.TownPosition(town);
            if (townPosition is not Point2d target)
            {
                _log($"「{town}」の位置が地図画像に無いので、着いたかは確かめずに走ります。");
                return true;
            }

            Confirm("マップを開いて町に着いたか確かめる", cancellationToken);
            if (EscapeIfInBattle(cancellationToken))
            {
                _log("歩いた後に戦闘になっていたので、町には着いていないとみなします。");
                return false;
            }

            var here = CreateNavigationRunner().LocatePlayer(cancellationToken);
            Press(SwitchButton.B, 800, "マップを閉じる", cancellationToken);
            if (here is null)
            {
                _log("現在地が分からなかったので、着いたとみなして走ります。");
                return true;
            }

            double distance = Math.Sqrt(Math.Pow(target.X - here.Value.Position.X, 2) + Math.Pow(target.Y - here.Value.Position.Y, 2));
            bool arrived = distance <= S.HatchArrivalRadius;
            _log($"歩いた後の現在地は地図画像の ({here.Value.Position.X:F0}, {here.Value.Position.Y:F0})・{here.Value.Area ?? "エリア不明"}、「{town}」まで {distance:F0}px（{S.HatchArrivalRadius:F0}px 以内なら着いた）→ {(arrived ? "着きました" : "着いていません")}。");
            return arrived;
        }

        private void Hatch(CancellationToken cancellationToken)
        {
            RequireOcr("「うまれた」の会話を読んで孵化を数える");
            QuitPicnicIfOpen(cancellationToken);

            CloseToField(cancellationToken);
            if (_atHatchSpot && S.ReturnToHatchSpotEveryBatches > 0 && !string.IsNullOrWhiteSpace(S.HatchRoute) &&
                ++_batchesAtSpot >= S.ReturnToHatchSpotEveryBatches)
            {
                // ぐるぐる走るうちに少しずつ場所がずれ、店の入口などへ寄っていくので、時々そらをとぶで町へ戻って走る場所へ歩き直す。
                _log($"{S.ReturnToHatchSpotEveryBatches} 回続けて同じ場所で走ったので、そらをとぶで町へ戻って走る場所へ歩き直します。");
                FlyToTownForHatch(cancellationToken);
                _atHatchSpot = false;
            }

            if (!_atHatchSpot)
            {
                _batchesAtSpot = 0;
                GoToHatchSpot(cancellationToken);
            }

            _atHatchSpot = true;
            if (EggsInParty < 0)
            {
                // この工程だけ実行したときなど、手持ちのタマゴの数が分からなければボックスを開いて数える。
                EggsInParty = CountEggsInParty(cancellationToken);
                if (EggsInParty == 0)
                {
                    throw new HatchStepException("手持ちにタマゴがありません。");
                }
            }

            int expected = EggsInParty;
            var timeout = TimeSpan.FromMinutes(Math.Max(0.1, S.HatchTimeoutMinutes));
            var progressClock = Stopwatch.StartNew();
            int otherDialogStreak = 0;
            int recoveries = 0;
            Confirm($"ぐるぐる走ってタマゴ {expected} 個の孵化を待つ（最大 {timeout.TotalMinutes:0.#} 分）", cancellationToken);
            _log($"タマゴ {expected} 個が孵るまで走り回ります（最大 {timeout.TotalMinutes:0.#} 分）。");

            int hatched = 0;
            var clock = Stopwatch.StartNew();
            var dialogClock = Stopwatch.StartNew();
            try
            {
                while (hatched < expected)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (clock.Elapsed > timeout)
                    {
                        throw new HatchRestartException($"{timeout.TotalMinutes:0.#} 分走っても {expected} 個中 {hatched} 個しか孵りませんでした。");
                    }

                    // 左スティックを前、右スティック（視点）を右に倒し続けると、ほぼ同じ場所で回る
                    // （左スティックだけを回すと視点が追いかけて少しずつずれ、町の外へ出てしまう）。
                    _controller.SendAutomaticReport(0, leftX: 0x80, leftY: 0x00, rightX: 0xFF, rightY: 0x80);
                    Sleep(S.CircleStepMilliseconds, cancellationToken);

                    if (dialogClock.ElapsedMilliseconds < S.DialogCheckMilliseconds)
                    {
                        continue;
                    }

                    dialogClock.Restart();
                    if (IsInBattle(cancellationToken))
                    {
                        _controller.ReleaseAutomaticInputs();
                        EscapeBattle(cancellationToken);
                        continue;
                    }

                    string text;
                    bool dialogWindow;
                    using (Mat frame = CaptureBase(cancellationToken))
                    {
                        text = ReadText(frame, DialogArea);
                        dialogWindow = HasDialogWindow(frame);
                    }

                    bool hatchDialog = text.Contains("うまれた", StringComparison.Ordinal) || text.Contains("生まれた", StringComparison.Ordinal) ||
                                       text.Contains("おや", StringComparison.Ordinal);
                    // 背景の模様を文字と読むことがあるので、画面の下に会話の窓（暗い地の枠）が出ている時だけ数える。
                    otherDialogStreak = !hatchDialog && dialogWindow && LooksLikeName(text) ? otherDialogStreak + 1 : 0;
                    string? stuck = otherDialogStreak >= Math.Max(1, S.StuckDialogChecks)
                        ? $"孵化と関係のない会話が開いています（{PokemonNameMatcher.Display(text)}）"
                        : S.NoHatchProgressMinutes > 0 && progressClock.Elapsed.TotalMinutes >= S.NoHatchProgressMinutes
                            ? $"{S.NoHatchProgressMinutes:0.#} 分走っても 1 匹も孵りません"
                            : null;
                    if (stuck is not null)
                    {
                        if (++recoveries > Math.Max(0, S.MaxStuckRecoveries))
                        {
                            throw new HatchRestartException($"走っている間に進まなくなり、{S.MaxStuckRecoveries} 回戻しても直りませんでした（{stuck}）。");
                        }

                        _controller.ReleaseAutomaticInputs();
                        int remaining = RecoverWhileHatching(stuck, cancellationToken);
                        if (expected - remaining != hatched)
                        {
                            _log($"手持ちのタマゴは残り {remaining} 個だったので、孵った数を {hatched} から {Math.Max(0, expected - remaining)} に直します。");
                            hatched = Math.Clamp(expected - remaining, 0, expected);
                        }

                        otherDialogStreak = 0;
                        progressClock.Restart();
                        dialogClock.Restart();
                        continue;
                    }

                    if (hatchDialog)
                    {
                        progressClock.Restart();
                    }

                    if (text.Contains("おや", StringComparison.Ordinal) && !IsHatchedText(text))
                    {
                        _log($"孵化が始まりました: {text}");
                        _controller.ReleaseAutomaticInputs();
                        Press(SwitchButton.A, 800, "「おや？」を送る", cancellationToken, confirm: false);
                        // 孵化の演出の間はスティックを放したまま待つ（倒し続けると画面がぐるぐる回って見える）。
                        text = WaitHatchAnimation(cancellationToken);
                        progressClock.Restart();
                        dialogClock.Restart();
                    }

                    if (IsHatchedText(text))
                    {
                        hatched++;
                        _log($"孵化しました（{hatched}/{expected}）: {text}");
                        _controller.ReleaseAutomaticInputs();
                        AdvanceDialog(cancellationToken);
                        dialogClock.Restart();
                    }
                }
            }
            finally
            {
                _controller.ReleaseAutomaticInputs();
            }

            _log($"タマゴ {hatched} 個が孵りました。");
            _lastHatchedCount = hatched;
        }

        /// <summary>会話の窓（画面の下の暗い地の枠）を見る範囲（1280x720 基準、窓の内側）。</summary>
        private static readonly Rect DialogWindowArea = new(345, 540, 590, 100);

        /// <summary>
        /// 画面の下に会話の窓が出ているか。窓の内側はほぼ一色の暗い地なので、暗い画素が 7 割以上あるかで見る
        /// （届いた画面では、会話の窓 0.88〜0.95、夜の町や夕方の町 0.43 以下、昼の町 0.1 以下）。
        /// </summary>
        public static bool HasDialogWindow(Mat baseBgr)
        {
            Rect area = DialogWindowArea.Intersect(new Rect(0, 0, baseBgr.Width, baseBgr.Height));
            if (area.Width <= 0 || area.Height <= 0)
            {
                return false;
            }

            using var region = new Mat(baseBgr, area);
            using var hsv = new Mat();
            using var dark = new Mat();
            Cv2.CvtColor(region, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(0, 0, 0), new Scalar(180, 139, 89), dark);
            return Cv2.CountNonZero(dark) >= area.Width * area.Height * 0.7;
        }

        /// <summary>ボックスを開いて、手持ちのタマゴを数える（閉じてフィールドへ戻る）。</summary>
        private int CountEggsInParty(CancellationToken cancellationToken)
        {
            RequireOcr("手持ちのタマゴを名前で数える");
            OpenBox(cancellationToken);
            int eggs = 0;
            for (int slot = 0; slot < BoxScreenVision.PartyCount; slot++)
            {
                BoxPosition position = BoxPosition.PartySlot(slot);
                MoveCursor(position, cancellationToken);
                using Mat frame = CaptureBase(cancellationToken);
                if (!BoxScreenVision.IsOccupied(frame, position))
                {
                    continue;
                }

                (string nickname, string species) = ReadNames(frame);
                if (IsName(nickname, species, EggName))
                {
                    eggs++;
                }
            }

            _log($"手持ちのタマゴは {eggs} 個です。");
            CloseToField(cancellationToken);
            return eggs;
        }

        /// <summary>戦闘のコマンドの「にげる」の欄（1280x720）。</summary>
        private static readonly Rect RunCommandArea = new(1030, 640, 160, 50);

        /// <summary>野生のポケモンとの戦闘中か（右下のコマンドに「にげる」が出ているか）。</summary>
        /// <summary>戦闘中なら逃げて true を返す。文字認識が使えなければ何もしない。</summary>
        private bool EscapeIfInBattle(CancellationToken cancellationToken)
        {
            if (_ocr is null || !IsInBattle(cancellationToken))
            {
                return false;
            }

            if (WantedPokemon is { } wanted)
            {
                StopIfShiny(wanted, cancellationToken);
                StopIfWanted(wanted, cancellationToken);
            }

            EscapeBattle(cancellationToken);
            return true;
        }

        private bool IsInBattle(CancellationToken cancellationToken)
        {
            using Mat frame = CaptureBase(cancellationToken);
            // 小さい文字の濁点は読み落としやすく、「にける」と読むことが多い。
            string text = ReadText(frame, RunCommandArea).Replace(" ", string.Empty);
            return text.Contains("にげる", StringComparison.Ordinal) || text.Contains("にける", StringComparison.Ordinal);
        }

        /// <summary>↓で「にげる」（行が黄色になる）に合わせて A で逃げる。逃げられなければ何度かやり直す。</summary>
        private void EscapeBattle(CancellationToken cancellationToken, bool quick = false)
        {
            BattlesEscaped++;
            _log($"野生のポケモンとの戦闘になったので、にげます（この実行で {BattlesEscaped} 回目）。");
            for (int attempt = 0; attempt < 5; attempt++)
            {
                for (int move = 0; move < 4; move++)
                {
                    using Mat frame = CaptureBase(cancellationToken);
                    using var area = new Mat(frame, RunCommandArea);
                    using var hsv = new Mat();
                    using var yellow = new Mat();
                    Cv2.CvtColor(area, hsv, ColorConversionCodes.BGR2HSV);
                    Cv2.InRange(hsv, new Scalar(18, 120, 150), new Scalar(38, 255, 255), yellow);
                    if (Cv2.CountNonZero(yellow) >= RunCommandArea.Width * RunCommandArea.Height * 0.3)
                    {
                        break;
                    }

                    Press(SwitchButton.DpadDown, 500, "「にげる」に合わせる", cancellationToken, confirm: false);
                }

                if (quick)
                {
                    Press(SwitchButton.A, 500, "にげる", cancellationToken, confirm: false);
                    if (WaitBrightField(7000, cancellationToken))
                    {
                        _log("にげました。");
                        return;
                    }
                }
                else
                {
                    Press(SwitchButton.A, 7000, "にげる", cancellationToken, confirm: false);
                }

                FinishDialog(cancellationToken);
                if (!IsInBattle(cancellationToken))
                {
                    _log("にげました。走るのを続けます。");
                    return;
                }
            }

            throw new HatchStepException("戦闘からにげられませんでした。");
        }

        /// <summary>この実行で戦闘からにげた回数。</summary>
        public int BattlesEscaped { get; private set; }

        /// <summary>「うまれた」の会話が消えるまで A で送る。</summary>
        /// <summary>
        /// 会話の欄に文字が残っていれば、消えるまで A で送る（最大 8 回）。フィールドの B は「しゃがむ」なので、会話を閉じるのに B は使わない。
        /// </summary>
        private void FinishDialog(CancellationToken cancellationToken)
        {
            if (_ocr is not { IsAvailable: true })
            {
                return;
            }

            for (int i = 0; i < 8; i++)
            {
                string text = ReadDialog(cancellationToken);
                if (text.Length == 0)
                {
                    return;
                }

                Press(SwitchButton.A, 800, $"残りの会話を送る（{PokemonNameMatcher.Display(text)}）", cancellationToken);
            }

            _log("会話の欄の文字が消えません。そのまま進みます。");
        }

        private static bool IsHatchedText(string text) =>
            text.Contains("うまれた", StringComparison.Ordinal) || text.Contains("生まれた", StringComparison.Ordinal);

        /// <summary>孵化の演出（「おや？」の後）にかかる時間の上限。これを過ぎたら、走るのに戻る。</summary>
        private const int HatchAnimationTimeoutMilliseconds = 30000;

        /// <summary>
        /// 「おや？」を送った後、スティックを放したまま「うまれた」の会話が出るのを待つ。読めた文字を返す（出なければ空）。
        /// 時間内に出なければ空を返し、呼んだ側はそのまま走るのに戻る（後の会話の確認で「うまれた」を拾える）。
        /// </summary>
        private string WaitHatchAnimation(CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < HatchAnimationTimeoutMilliseconds)
            {
                Sleep(500, cancellationToken);
                string text = ReadDialog(cancellationToken);
                if (IsHatchedText(text))
                {
                    return text;
                }
            }

            _log($"孵化の演出の後の「うまれた」が {HatchAnimationTimeoutMilliseconds / 1000} 秒たっても読めないので、走るのに戻ります。");
            return string.Empty;
        }

        private void AdvanceDialog(CancellationToken cancellationToken)
        {
            for (int i = 0; i < 6; i++)
            {
                Press(SwitchButton.A, 900, "孵化の会話を送る", cancellationToken, confirm: false);
                string text = ReadDialog(cancellationToken);
                if (!text.Contains("うまれた", StringComparison.Ordinal) && !text.Contains("生まれた", StringComparison.Ordinal))
                {
                    return;
                }
            }
        }

        private string ReadDialog(CancellationToken cancellationToken, bool picnic = false)
        {
            using Mat frame = CaptureBase(cancellationToken);
            return ReadText(frame, picnic ? PicnicDialogArea : DialogArea);
        }

        // ------------------------------------------------------------------
        // 8. 色違いの確認
        // ------------------------------------------------------------------

        private void CheckShiny(CancellationToken cancellationToken)
        {
            OpenBox(cancellationToken);
            Rect shinyArea = new(S.ShinyMarkX, S.ShinyMarkY, S.ShinyMarkWidth, S.ShinyMarkHeight);
            var hatched = new List<int>();
            var scores = new Dictionary<int, double>();
            int keptThisBatch = 0;
            for (int slot = S.EggFirstPartySlot - 1; slot < BoxScreenVision.PartyCount; slot++)
            {
                BoxPosition position = BoxPosition.PartySlot(slot);
                MoveCursor(position, cancellationToken);
                Sleep(S.CursorWaitMilliseconds, cancellationToken);
                using Mat frame = CaptureBase(cancellationToken);
                if (!BoxScreenVision.IsOccupied(frame, position))
                {
                    _log($"手持ち{slot + 1}は空です。");
                    continue;
                }

                (string nickname, string species) = ReadNames(frame);
                if (!HasName(nickname, species))
                {
                    _log($"手持ち{slot + 1}は名前が出ないので、空とみなします。");
                    continue;
                }

                if (IsName(nickname, species, EggName))
                {
                    _log($"手持ち{slot + 1}はまだタマゴです。");
                    continue;
                }

                double score = BoxScreenVision.ShinyMarkScore(frame, shinyArea);
                scores[slot] = score;
                bool shiny = score >= S.ShinyMarkThreshold;
                _log($"手持ち{slot + 1}: {PokemonNameMatcher.Display(nickname)}　色違いマーク {score:F3}（しきい値 {S.ShinyMarkThreshold:F3}）{(shiny ? " → 色違い候補！" : "")}");
                if (shiny)
                {
                    string name = PokemonNameMatcher.Display(nickname);
                    PokemonGender wanted = Egg.ShinyGender;
                    PokemonGender gender = BoxScreenVision.ReadGender(frame);
                    string genderText = gender == PokemonGender.Unknown ? "" : $"{GenderName(gender)}の";
                    bool unclear = wanted != PokemonGender.Unknown && gender == PokemonGender.Unknown;
                    if (wanted == PokemonGender.Unknown || gender == wanted || unclear)
                    {
                        string found = unclear
                            ? $"手持ち{slot + 1}に色違い候補（{name}）が見つかりましたが、性別が読めません。"
                            : $"手持ち{slot + 1}に{genderText}色違い候補（{name}）が見つかりました。";
                        bool switching = HasNextTarget?.Invoke() == true;
                        if (!Egg.ContinueAfterShiny && !switching)
                        {
                            throw new ShinyFoundException(found + "安全のため止めます。");
                        }

                        // 「色違いが出ても残りのタマゴをかえす」: 逃がさずに残し、残りのタマゴをかえしたら終わる（新しいタマゴは作りに行かない）。
                        // 次のポケモンが予約されていれば、終わらずにそのポケモンへ切りかえる（TrySwitchToNext）。
                        FinishWhenEggsRunOut = true;
                        SwitchWhenEggsRunOut = true;
                        KeepShiny(slot, name, found + (switching
                            ? "逃がさずに残し、残りのタマゴをかえしてから、予約された次のポケモンに切りかえます。"
                            : "逃がさずに残し、残りのタマゴをかえしてから終わります。"));
                    }
                    else
                    {
                        // 違う性別の色違いは逃がさずに残す（色違いマークの値が高いので、逃がす工程でも選ばれない）。知らせて孵化を続ける。
                        KeepShiny(slot, name, $"手持ち{slot + 1}に{genderText}色違い候補（{name}）が出ました。欲しいのは{GenderName(wanted)}なので、逃がさずに残して孵化を続けます。");
                    }

                    keptThisBatch++;
                }

                hatched.Add(slot);
            }

            // 最後の回のようにタマゴが 5 個より少ないときは、前の回に孵ったポケモンが手持ちに残っているので、孵った数だけ数える。
            int newlyHatched = _lastHatchedCount >= 0 ? Math.Min(_lastHatchedCount, hatched.Count) : hatched.Count;
            _lastHatchedCount = -1;
            HatchedTotal += newlyHatched;
            _log((keptThisBatch > 0 ? $"色違い候補を {keptThisBatch} 匹残しました" : "色違いはいませんでした") +
                 $"（確かめたのは {hatched.Count} 匹、今回孵ったのは {newlyHatched} 匹、この実行で {HatchedTotal} 匹）。");
            EggsInParty = -1;
            // 切りかえを頼まれた後は、設定がオフでも、色違いでなかったポケモンを逃がしてから切りかえる。
            if ((S.ReleaseHatched || IsPauseRequested) && hatched.Count > 0)
            {
                hatched = ReleaseHatchedInParty(hatched, scores, newlyHatched, shinyArea, cancellationToken);
            }

            _eggSlots.Clear();
            if (!S.MoveHatchedToBox || hatched.Count == 0)
            {
                return;
            }

            int box = Egg.Hatch.BoxIndex;
            if (box < 0 || box >= BoxCount)
            {
                _log("孵化ポケモンのボックスが決まっていないので、孵ったポケモンは手持ちに残します。");
                return;
            }

            if (ReservedBoxes().Contains(box))
            {
                _log($"孵ったポケモンを入れるボックスの{BoxName(box)}は親・孵化用のポケモンのボックスなので、孵ったポケモンは手持ちに残します（タマゴの補充でタマゴのボックスと入れかわります）。");
                return;
            }

            GoToBox(box, cancellationToken);
            // 手持ちは抜けると上に詰まるので、下の位置から移す。
            hatched.Reverse();
            for (int i = 0; i < hatched.Count; i++)
            {
                BoxPosition empty = VerifiedEmptyCell(cancellationToken);
                if (!empty.IsValid)
                {
                    throw new HatchStopException($"{BoxName(box)}に空きが足りないため、孵ったポケモンを全部は移せませんでした。");
                }

                _log($"手持ち{hatched[i] + 1}を{BoxName(box)}の{empty}へ移します。");
                MovePokemon(BoxPosition.PartySlot(hatched[i]), empty, cancellationToken);
            }
        }

        // ------------------------------------------------------------------
        // メニュー
        // ------------------------------------------------------------------

        private void OpenMainMenu(CancellationToken cancellationToken)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (Analyze(cancellationToken).Screen == GameScreen.MainMenu)
                {
                    return;
                }

                // 草むらで野生のポケモンとの戦闘になっていると X ではメニューが開かないので、先に逃げる。
                EscapeIfInBattle(cancellationToken);
                Press(SwitchButton.X, S.ButtonWaitMilliseconds, "メニューを開く", cancellationToken);
                if (TryWaitScreen(screen => screen == GameScreen.MainMenu, TimeSpan.FromSeconds(3), cancellationToken))
                {
                    return;
                }
            }

            throw new HatchStepException("X を押してもメニューが開きません。フィールドにいるか確認してください。");
        }

        /// <summary>黄色いカーソルの位置を見ながら、上下で index の項目へ動かす。</summary>
        private void SelectCursorItem(GameScreen screen, int index, string what, CancellationToken cancellationToken)
        {
            int unknown = 0;
            for (int step = 0; step < 20; step++)
            {
                VisionResult result = Analyze(cancellationToken);
                if (result.Screen != screen)
                {
                    throw new HatchStepException($"{what}の画面（{screen}）ではなくなりました（判定: {result.Screen}）。");
                }

                if (result.CursorIndex == index)
                {
                    return;
                }

                if (result.CursorIndex < 0)
                {
                    if (screen == GameScreen.MainMenu && unknown == 0)
                    {
                        // メニューのカーソルは前に選んだ場所を覚えているので、決まった回数ではなく画面のカーソルの位置を見て動かす。
                        // カーソルが左の手持ちの列にあると右の列（バッグ・ボックス・ピクニック…）のカーソルとして判定できないので、
                        // 右を 1 回押して右の列へ移す（初めて開いたときは X → 右 → 下 → 下 → A でピクニック）。
                        Press(SwitchButton.DpadRight, S.CursorWaitMilliseconds, $"{what}のカーソルを右の列へ", cancellationToken);
                    }

                    if (++unknown > 5)
                    {
                        throw new HatchStepException($"{what}のカーソルの位置が分かりません。");
                    }

                    Sleep(200, cancellationToken);
                    continue;
                }

                SwitchButton direction = result.CursorIndex < index ? SwitchButton.DpadDown : SwitchButton.DpadUp;
                Press(direction, S.CursorWaitMilliseconds, $"{what}のカーソル {result.CursorIndex} → {index}", cancellationToken);
            }

            throw new HatchStepException($"{what}のカーソルを {index} 番目に動かせませんでした。");
        }

        // ------------------------------------------------------------------
        // ボックス
        // ------------------------------------------------------------------

        private int BoxCount => Math.Max(1, Egg.BoxNames.Count);

        private string BoxName(int index) =>
            index >= 0 && index < Egg.BoxNames.Count ? Egg.BoxNames[index] : $"ボックス{index + 1}";

        /// <summary>
        /// ピクニック画面ならピクニックを終わる。Y の後に「やめますか」の確認が出るので A で終わる
        /// （実機で毎回通った操作: Y 100ms → 2 秒待つ → A 100ms → 7 秒待つ）。
        /// ピクニック中は X でメニューが開かない（ポケモンのそばでは「あらう」になる）ので、ボックスを開く前にも呼ぶ。
        /// </summary>
        private void QuitPicnicIfOpen(CancellationToken cancellationToken)
        {
            if (_analyzer is not null && Analyze(cancellationToken).Screen == GameScreen.Picnic)
            {
                QuitPicnic(cancellationToken);
            }
        }

        private void QuitPicnic(CancellationToken cancellationToken)
        {
            // ピクニックが始まった直後などは、ボタンが効かずに確認が出ないことがあるので、確認が出るまで押し直す（15 秒くらいまで）。
            var clock = Stopwatch.StartNew();
            int attempt = 0;
            while (true)
            {
                attempt++;
                Press(S.PicnicQuitButton, S.PicnicQuitConfirmWaitMilliseconds, attempt == 1 ? "ピクニックを終わる" : $"ピクニックを終わる（{attempt} 回目）", cancellationToken);
                if (_ocr is null)
                {
                    break;
                }

                string text = ReadDialog(cancellationToken);
                if (text.Contains("やめよう", StringComparison.Ordinal) || text.Contains("やめますか", StringComparison.Ordinal) ||
                    text.Contains("はい", StringComparison.Ordinal))
                {
                    break;
                }

                if (clock.ElapsedMilliseconds > 15000)
                {
                    throw new HatchStepException("ピクニックを終わるボタンを押しても「やめようか？」が出ません。ピクニックを終わるボタンの設定を確認してください。");
                }

                _log($"「ピクニックを やめようか？」が出ないので、少し待ってもう一度押します（読めた文字: {(text.Length == 0 ? "なし" : text)}）。");
                Sleep(1000, cancellationToken);
                if (attempt >= 2)
                {
                    // しゃがんでいると、ピクニックを終わるボタンが効かない。
                    Press(SwitchButton.B, 1000, "しゃがんでいたら立つ", cancellationToken, confirm: false);
                }
            }

            Press(SwitchButton.A, S.PicnicQuitDoneWaitMilliseconds, "「やめようか？」に はい", cancellationToken);
            for (int again = 0; again < 2 && _ocr is not null && ReadDialog(cancellationToken).Contains("やめよう", StringComparison.Ordinal); again++)
            {
                Press(SwitchButton.A, S.PicnicQuitDoneWaitMilliseconds, "「やめようか？」が残っているので、もう一度 はい", cancellationToken);
            }

            if (Analyze(cancellationToken).Screen == GameScreen.Picnic)
            {
                throw new HatchStepException("ピクニックを終われませんでした。ピクニックを終わるボタンと待ち時間の設定を確認してください。");
            }

            _log("ピクニックを終わりました。");
        }

        private void OpenBox(CancellationToken cancellationToken)
        {
            RequireAnalyzer("メニュー・ボックス画面");
            if (Analyze(cancellationToken).Screen == GameScreen.Box)
            {
                return;
            }

            QuitPicnicIfOpen(cancellationToken);

            OpenMainMenu(cancellationToken);
            SelectCursorItem(GameScreen.MainMenu, S.MenuBoxIndex, "メニュー", cancellationToken);
            Press(SwitchButton.A, S.ButtonWaitMilliseconds, "ボックスを選ぶ", cancellationToken);
            WaitScreen(screen => screen == GameScreen.Box, TimeSpan.FromSeconds(8), "ボックス画面になりません。", cancellationToken);
            Sleep(800, cancellationToken);
            _lastCursor = BoxPosition.None;
            _log("ボックスを開きました。");
        }

        /// <summary>メニュー・ボックスを B で閉じてフィールドへ戻る。</summary>
        private void CloseToField(CancellationToken cancellationToken)
        {
            if (_analyzer is null)
            {
                return;
            }

            for (int i = 0; i < 6; i++)
            {
                GameScreen screen = Analyze(cancellationToken).Screen;
                if (screen is not (GameScreen.Box or GameScreen.MainMenu))
                {
                    return;
                }

                Press(SwitchButton.B, 900, screen == GameScreen.Box ? "ボックスを閉じる" : "メニューを閉じる", cancellationToken);
            }

            throw new HatchStepException("B を押してもメニュー・ボックスが閉じません。");
        }

        /// <summary>ボックス名を文字認識で読み、L/R で目的のボックスへ切りかえる。</summary>
        private void GoToBox(int target, CancellationToken cancellationToken)
        {
            RequireOcr("ボックス名を読む");
            MoveCursorForBoxName(cancellationToken);
            int unknown = 0;
            int presses = 0;
            // 一度決めた向き（R か L）は変えない。読み違いで今のボックスの番号が揺れても、行ったり来たりしないように。
            SwitchButton? direction = null;
            int expected = -1;
            for (int attempt = 0; attempt < BoxCount * 4 + 12 && presses <= BoxCount + 2; attempt++)
            {
                using Mat frame = CaptureBase(cancellationToken);
                BoxPosition cursor = BoxScreenVision.DetectCursor(frame, out _);
                if (cursor.IsValid && !BoxScreenVision.CanReadBoxName(cursor))
                {
                    // 切りかえの途中でカーソルが動いたときなど。名前の吹き出しやカーソルが重なるので読み直す。
                    MoveCursorForBoxName(cancellationToken);
                    continue;
                }

                (string text, int current) = ReadBoxName(frame);
                // 同じ名前と読めるボックスが並んでいても進めるよう、押した回数から数えた位置と名前が合えば、その位置とみなす。
                current = Disambiguate(current, expected);
                if (current == target)
                {
                    _viewBox = target;
                    return;
                }

                if (current < 0)
                {
                    // 読み違いのことがあるので、すぐには切りかえず何回か読み直す。
                    if (++unknown % 3 != 0)
                    {
                        Sleep(250, cancellationToken);
                        continue;
                    }

                    if (unknown > 9)
                    {
                        throw new HatchStopException(
                            $"ボックス名「{PokemonNameMatcher.Display(text)}」がボックス名の一覧にありません。「ボックス名を編集…」でゲームのボックス名に合わせてください。");
                    }
                }
                else
                {
                    unknown = 0;
                }

                if (direction is null)
                {
                    int forward = current < 0 ? 0 : ((target - current) % BoxCount + BoxCount) % BoxCount;
                    direction = current < 0 || forward <= BoxCount / 2 ? SwitchButton.R : SwitchButton.L;
                }

                SwitchButton button = direction.Value;
                presses++;
                expected = current < 0 ? -1 : ((current + (button == SwitchButton.R ? 1 : -1)) % BoxCount + BoxCount) % BoxCount;
                Press(button, 700, $"ボックスを切りかえる（今: {PokemonNameMatcher.Display(text)} → {BoxName(target)}）", cancellationToken);
            }

            throw new HatchStepException($"{BoxName(target)}に切りかえられませんでした。");
        }

        /// <summary>
        /// 読んだボックスの位置 read が、L/R を押した回数から数えた位置 expected と違っても、
        /// 2 つのボックス名が同じ名前と読める（ちゃんぴおんず と チャンピオンズ など）なら expected とみなす。
        /// </summary>
        private int Disambiguate(int read, int expected)
        {
            if (read < 0 || expected < 0 || read == expected || expected >= BoxCount)
            {
                return read;
            }

            return PokemonNameMatcher.SameBoxName(BoxName(read), BoxName(expected)) ? expected : read;
        }

        /// <summary>
        /// ボックス名を読む前に、カーソルをボックス名に重ならない位置（2 段目より下のマスか手持ち）へ動かす。
        /// ボックス名の欄や 1 段目のマスにカーソルがあると、黄色地・三角・ポケモン名の吹き出しで文字が隠れて読み違える。
        /// </summary>
        private void MoveCursorForBoxName(CancellationToken cancellationToken)
        {
            BoxPosition current = DetectCursor(cancellationToken, attempts: 3);
            if (!current.IsValid)
            {
                current = _lastCursor;
            }

            if (BoxScreenVision.CanReadBoxName(current))
            {
                return;
            }

            BoxPosition safe = current.Area == BoxArea.Box
                ? BoxPosition.Cell(1, current.Column)
                : BoxPosition.Cell(1, 0);
            _log($"ボックス名に重ならないよう、カーソルを{safe}へ動かします。");
            MoveCursor(safe, cancellationToken);
            Sleep(S.CursorWaitMilliseconds, cancellationToken);
        }

        /// <summary>今のボックスでポケモンがいるマス（上の段から、行ったり来たりの順）。</summary>
        private List<BoxPosition> OccupiedCells(CancellationToken cancellationToken)
        {
            using Mat frame = CaptureBase(cancellationToken);
            return SnakeOrder().Where(cell => BoxScreenVision.IsOccupied(frame, cell)).ToList();
        }

        private IEnumerable<BoxPosition> EmptyCells(CancellationToken cancellationToken)
        {
            using Mat frame = CaptureBase(cancellationToken);
            return SnakeOrder().Where(cell => !BoxScreenVision.IsOccupied(frame, cell)).ToList();
        }

        /// <summary>親・孵化用のポケモンを置くボックス（孵化メニューで選んだボックス）。</summary>
        private HashSet<int> ReservedBoxes() =>
            new[] { Egg.Parent1.BoxIndex, Egg.Parent2.BoxIndex, HatcherBoxIndex }.Where(box => box >= 0 && box < BoxCount).ToHashSet();

        /// <summary>
        /// 手持ちを預けるマスを、今のボックスから R で順に探す。avoidReserved なら親・孵化用のポケモンのボックスは飛ばす。
        /// </summary>
        private BoxPosition DepositCell(bool avoidReserved, ref int boxesTried, CancellationToken cancellationToken)
        {
            HashSet<int> reserved = avoidReserved ? ReservedBoxes() : new HashSet<int>();
            while (true)
            {
                int index = -1;
                if (reserved.Count > 0)
                {
                    MoveCursorForBoxName(cancellationToken);
                    using Mat frame = CaptureBase(cancellationToken);
                    index = ReadBoxName(frame).Index;
                }

                if (index >= 0 && reserved.Contains(index))
                {
                    _log($"{BoxName(index)}は親・孵化用のポケモンのボックスなので、ほかのボックスへ預けます。");
                }
                else
                {
                    BoxPosition empty = VerifiedEmptyCell(cancellationToken);
                    if (empty.IsValid)
                    {
                        return empty;
                    }

                    _log("このボックスに空きがないので、次のボックスへ進みます。");
                }

                if (++boxesTried >= BoxCount)
                {
                    throw new HatchStopException("手持ちを預ける空きのあるボックスが見つかりません。");
                }

                Press(SwitchButton.R, 700, "次のボックスへ", cancellationToken);
            }
        }

        /// <summary>
        /// 今のボックスの空きのマスを、カーソルを合わせて右上に名前が出ないことを確かめてから返す（無ければ BoxPosition.None）。
        /// 色の薄いアイコン（ヌメラ・クレッフィなど）は空きと見間違えることがあり、そのまま置くと元からいたポケモンと入れかわってしまう。
        /// 名前が出たマスは空きではないとみなして、次の空きを確かめる。
        /// </summary>
        private BoxPosition VerifiedEmptyCell(CancellationToken cancellationToken)
        {
            List<BoxPosition> candidates = EmptyCells(cancellationToken).ToList();
            if (_ocr is null)
            {
                return candidates.FirstOrDefault(BoxPosition.None);
            }

            foreach (BoxPosition cell in candidates)
            {
                MoveCursor(cell, cancellationToken);
                Sleep(S.CursorWaitMilliseconds, cancellationToken);
                string nickname, species;
                double score;
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    (nickname, species) = ReadNames(frame);
                    score = BoxScreenVision.OccupancyScore(frame, cell);
                }

                // 置く前の確かめでは、迷ったらポケモンがいるとみなす（1 文字や数字だけのニックネームもあるので、文字が少しでも読めたら空きにしない）。
                if (string.IsNullOrWhiteSpace(nickname) && string.IsNullOrWhiteSpace(species))
                {
                    return cell;
                }

                _log($"{cell}は空きに見えましたが「{PokemonNameMatcher.Display(string.IsNullOrWhiteSpace(nickname) ? species : nickname)}」がいるので、次の空きを探します（空きの判定 {score:F3}、しきい値 {BoxScreenVision.OccupiedThreshold:F3}）。");
            }

            return BoxPosition.None;
        }

        /// <summary>
        /// 今のボックスから R で順に切りかえ、ポケモンが 1 匹もいないボックスを開く。
        /// 全部のボックスを見ても空のボックスが無ければ、元のボックスに戻って続ける（タマゴはそのボックスの空きに入る）。
        /// </summary>
        /// <summary>
        /// 受け取ったタマゴが入るボックスを開く。AUTO の画面で選んだボックスがあればそこを、無ければ空のボックスを探す。
        /// 選んだボックスに空きが無い時や空のボックスが無い時は、空きのある次のボックスへ進む。親・孵化用のポケモンのボックスは使わない。
        /// </summary>
        private void OpenEggLandingBox(CancellationToken cancellationToken)
        {
            HashSet<int> reserved = ReservedBoxes();
            int chosen = Egg.EggLandingBoxIndex;
            if (chosen >= 0 && chosen < BoxCount)
            {
                if (reserved.Contains(chosen))
                {
                    _log($"タマゴを入れるボックスに選んだ{BoxName(chosen)}は親・孵化用のポケモンのボックスなので使わず、空きのある次のボックスを探します。");
                }
                else
                {
                    GoToBox(chosen, cancellationToken);
                }
            }
            else if (S.MoveToEmptyBoxAfterGather && MoveToEmptyBox(reserved, cancellationToken))
            {
                return;
            }

            for (int pressed = 0; pressed < BoxCount; pressed++)
            {
                if (pressed > 0)
                {
                    Press(SwitchButton.R, 700, "次のボックスへ（タマゴを入れる空きを探す）", cancellationToken);
                }

                MoveCursorForBoxName(cancellationToken);
                using Mat frame = CaptureBase(cancellationToken);
                (string text, int index) = ReadBoxName(frame);
                string label = index >= 0 ? BoxName(index) : $"ボックス「{PokemonNameMatcher.Display(text)}」";
                if (index < 0)
                {
                    // どのボックスか分からないと、親のボックスかどうか確かめられない。
                    _log($"{label}の名前が読めないので、ここにはタマゴを入れません。");
                    continue;
                }

                if (reserved.Contains(index))
                {
                    _log($"{label}は親・孵化用のポケモンのボックスなので、タマゴは入れません。");
                    continue;
                }

                int free = BoxScreenVision.AllPositions().Count(position => position.Area == BoxArea.Box && !BoxScreenVision.IsOccupied(frame, position));
                if (free > 0)
                {
                    _log($"{label}を開きました（空き {free} マス）。受け取ったタマゴはここに入ります。");
                    return;
                }

                _log($"{label}に空きがないので、次のボックスへ進みます。");
            }

            throw new HatchStopException("受け取ったタマゴを入れる空きのあるボックスがありません（親・孵化用のポケモンのボックスは使いません）。ボックスを空けてください。");
        }

        /// <summary>空のボックスを開いて true を返す。親・孵化用のポケモンのボックスは飛ばす。見つからなければ false。</summary>
        private bool MoveToEmptyBox(HashSet<int> reserved, CancellationToken cancellationToken)
        {
            for (int pressed = 0; pressed < BoxCount; pressed++)
            {
                if (pressed > 0)
                {
                    Press(SwitchButton.R, 700, "次のボックスへ（空のボックスを探す）", cancellationToken);
                }

                MoveCursorForBoxName(cancellationToken);
                using Mat frame = CaptureBase(cancellationToken);
                int occupied = BoxScreenVision.AllPositions().Count(position => position.Area == BoxArea.Box && BoxScreenVision.IsOccupied(frame, position));
                if (occupied == 0)
                {
                    (string text, int index) = ReadBoxName(frame);
                    if (index >= 0 && reserved.Contains(index))
                    {
                        continue;
                    }

                    _log($"空のボックス{(index >= 0 ? $"（{BoxName(index)}）" : $"「{PokemonNameMatcher.Display(text)}」")}を開きました。受け取ったタマゴはここに入ります。");
                    return true;
                }
            }

            // 一周して元のボックスに戻っている。
            _log("空のボックスが見つからなかったので、空きのあるボックスを探します（親・孵化用のポケモンのボックスには入れません）。");
            return false;
        }

        /// <summary>
        /// ピクニックの前に、手持ちが親 2 匹（と孵化用のポケモン）だけになっているか確かめる。ほかのポケモンがいると別の種類のタマゴができるので止める。
        /// </summary>
        private void VerifyPartyBeforePicnic(IEnumerable<string> parentNames, CancellationToken cancellationToken)
        {
            var allowed = parentNames.Where(name => !string.IsNullOrWhiteSpace(name)).ToList();
            // 町からやり直した時は、受け取ったタマゴが手持ちに残っていることがある。タマゴはタマゴのでき方に関わらない。
            allowed.Add(EggName);
            if (!string.IsNullOrWhiteSpace(HatcherName))
            {
                allowed.Add(HatcherName);
            }

            var party = new List<string>();
            for (int slot = 0; slot < BoxScreenVision.PartyCount; slot++)
            {
                (string nickname, string species) = ReadPartyName(slot, cancellationToken);
                if (!HasName(nickname, species))
                {
                    continue;
                }

                string shown = PokemonNameMatcher.Display(string.IsNullOrWhiteSpace(species) ? nickname : species);
                if (!allowed.Any(name => IsName(nickname, species, name)))
                {
                    // 読み違いのことがあるので、もう一度読んでから決める。
                    Sleep(400, cancellationToken);
                    (nickname, species) = ReadPartyName(slot, cancellationToken);
                    shown = PokemonNameMatcher.Display(string.IsNullOrWhiteSpace(species) ? nickname : species);
                }

                if (!HasName(nickname, species))
                {
                    continue;
                }

                if (!allowed.Any(name => IsName(nickname, species, name)))
                {
                    throw new HatchStopException($"手持ち{slot + 1}に親と孵化用のポケモン以外の「{shown}」がいます。別の種類のタマゴができるので、ピクニックの前に止めます。");
                }

                party.Add($"{slot + 1}:{shown}");
            }

            _log($"手持ちは親と孵化用のポケモンだけです（{string.Join("、", party)}）。");
        }

        private static IEnumerable<BoxPosition> SnakeOrder()
        {
            for (int row = 0; row < BoxScreenVision.Rows; row++)
            {
                for (int i = 0; i < BoxScreenVision.Columns; i++)
                {
                    int column = row % 2 == 0 ? i : BoxScreenVision.Columns - 1 - i;
                    yield return BoxPosition.Cell(row, column);
                }
            }
        }

        /// <summary>from のポケモンをつかんで to に置く（to にポケモンがいれば入れかわる）。</summary>
        private void MovePokemon(BoxPosition from, BoxPosition to, CancellationToken cancellationToken)
        {
            string? keptShiny = null;
            if (from.Area == BoxArea.Party && _keptShiny.Remove(from.Row, out string? keptName))
            {
                keptShiny = keptName;
            }

            if (_eggSlots.Count > 0 && (from.Area == BoxArea.Party || to.Area == BoxArea.Party))
            {
                // 手持ちが動いたら、どの欄にタマゴを入れたかは分からなくなる（逃がす候補にしない）。
                _eggSlots.Clear();
            }

            MoveCursor(from, cancellationToken);
            MoveSnapshot? snapshot = TakeMoveSnapshot(to, cancellationToken);
            bool grabbed = Press(S.GrabButton, S.ButtonWaitMilliseconds, $"{from} のポケモンをつかむ", cancellationToken);
            MoveCursor(to, cancellationToken);
            bool dropped = Press(S.DropButton, S.ButtonWaitMilliseconds + 300, $"{to} に置く", cancellationToken);
            TrackMove(from, to, snapshot, grabbed && dropped);
            if (keptShiny is not null)
            {
                OnKeptShinyMoved(keptShiny, to);
            }
        }

        /// <summary>カーソルを position へ動かして、右上の名前（ニックネーム・2 行目）を読む。</summary>
        private (string Nickname, string Species) ReadSelectedName(BoxPosition position, CancellationToken cancellationToken)
        {
            MoveCursor(position, cancellationToken);
            Sleep(S.CursorWaitMilliseconds, cancellationToken);
            using Mat frame = CaptureBase(cancellationToken);
            return ReadNames(frame);
        }

        private (string Nickname, string Species) ReadNames(Mat baseBgr) =>
            (ReadText(baseBgr, BoxScreenVision.NicknameArea), ReadText(baseBgr, BoxScreenVision.SpeciesArea));

        /// <summary>
        /// 右上の名前（ニックネーム・2 行目）が name（日本語のポケモン名やニックネーム）と一致するか。
        /// 外国のポケモンはその国の言葉の名前で出る（例: タマゲタケ → Foongus）ので、図鑑の英語名とも比べる。
        /// </summary>
        private static bool IsName(string nickname, string species, string name) =>
            PokemonNameMatcher.Matches(nickname, name) || PokemonNameMatcher.Matches(species, name) ||
            (EnglishNameOf(name) is { Length: > 0 } english &&
             (PokemonNameMatcher.MatchesLatin(nickname, english) || PokemonNameMatcher.MatchesLatin(species, english)));

        private static readonly Dictionary<string, string> EnglishNames = new(StringComparer.Ordinal);

        /// <summary>日本語のポケモン名から図鑑の英語名を引く（見つからなければ空）。</summary>
        private static string EnglishNameOf(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return string.Empty;
            }

            lock (EnglishNames)
            {
                if (!EnglishNames.TryGetValue(name, out string? english))
                {
                    try
                    {
                        english = PokemonData.PokemonDatabase.All.FirstOrDefault(entry => entry.Name == name.Trim())?.NameEn ?? string.Empty;
                    }
                    catch (Exception)
                    {
                        english = string.Empty;
                    }

                    EnglishNames[name] = english;
                }

                return english;
            }
        }

        /// <summary>
        /// 黄色いマスの位置を見ながら十字キーで target へ動かす。
        /// ポケモンをつかんでいる間などで位置が読めないときは、押したボタンから位置を予想して進める。
        /// </summary>
        private void MoveCursor(BoxPosition target, CancellationToken cancellationToken)
        {
            BoxPosition current = DetectCursor(cancellationToken, attempts: 3);
            if (!current.IsValid)
            {
                current = _lastCursor;
            }

            if (!current.IsValid)
            {
                throw new HatchStepException("ボックスのカーソルの位置が分かりません（黄色いマスが見つかりません）。");
            }

            for (int step = 0; step < 40; step++)
            {
                if (current == target)
                {
                    _lastCursor = target;
                    return;
                }

                SwitchButton direction = NextDirection(current, target);
                Press(direction, S.CursorWaitMilliseconds, $"カーソル {current} → {target}", cancellationToken);
                BoxPosition predicted = Predict(current, direction);
                BoxPosition detected = DetectCursor(cancellationToken, attempts: 2);
                current = detected.IsValid ? detected : predicted;
            }

            throw new HatchStepException($"カーソルを{target}へ動かせませんでした。");
        }

        private BoxPosition DetectCursor(CancellationToken cancellationToken, int attempts)
        {
            for (int i = 0; i < attempts; i++)
            {
                using Mat frame = CaptureBase(cancellationToken);
                BoxPosition position = BoxScreenVision.DetectCursor(frame, out _);
                if (position.IsValid)
                {
                    _lastCursor = position;
                    return position;
                }

                Sleep(120, cancellationToken);
            }

            return BoxPosition.None;
        }

        private static SwitchButton NextDirection(BoxPosition current, BoxPosition target)
        {
            if (current.Area == BoxArea.Header)
            {
                return SwitchButton.DpadDown;
            }

            if (current.Area == BoxArea.Party)
            {
                if (target.Area == BoxArea.Party || current.Row != target.Row)
                {
                    return target.Row > current.Row ? SwitchButton.DpadDown : SwitchButton.DpadUp;
                }

                return SwitchButton.DpadRight;
            }

            // ボックスの中
            if (target.Area == BoxArea.Party)
            {
                int row = Math.Min(target.Row, BoxScreenVision.Rows - 1);
                if (current.Column > 0)
                {
                    return SwitchButton.DpadLeft;
                }

                if (current.Row != row)
                {
                    return row > current.Row ? SwitchButton.DpadDown : SwitchButton.DpadUp;
                }

                return SwitchButton.DpadLeft;
            }

            if (current.Column != target.Column)
            {
                return target.Column > current.Column ? SwitchButton.DpadRight : SwitchButton.DpadLeft;
            }

            return target.Row > current.Row ? SwitchButton.DpadDown : SwitchButton.DpadUp;
        }

        private static BoxPosition Predict(BoxPosition current, SwitchButton direction)
        {
            if (current.Area == BoxArea.Header)
            {
                // ボックス名の欄から下へ動いたときの列は決まらないので、黄色いマスの判定に任せる（読めなければ左端とみなす）。
                return direction == SwitchButton.DpadDown ? BoxPosition.Cell(0, 0) : current;
            }

            if (current.Area == BoxArea.Party)
            {
                return direction switch
                {
                    SwitchButton.DpadUp => BoxPosition.PartySlot(Math.Max(0, current.Row - 1)),
                    SwitchButton.DpadDown => BoxPosition.PartySlot(Math.Min(BoxScreenVision.PartyCount - 1, current.Row + 1)),
                    SwitchButton.DpadRight => BoxPosition.Cell(Math.Min(current.Row, BoxScreenVision.Rows - 1), 0),
                    _ => current
                };
            }

            return direction switch
            {
                SwitchButton.DpadUp => current.Row == 0 ? BoxPosition.BoxHeader : BoxPosition.Cell(current.Row - 1, current.Column),
                SwitchButton.DpadDown => BoxPosition.Cell(Math.Min(BoxScreenVision.Rows - 1, current.Row + 1), current.Column),
                SwitchButton.DpadLeft => current.Column == 0
                    ? BoxPosition.PartySlot(current.Row)
                    : BoxPosition.Cell(current.Row, current.Column - 1),
                SwitchButton.DpadRight => BoxPosition.Cell(current.Row, Math.Min(BoxScreenVision.Columns - 1, current.Column + 1)),
                _ => current
            };
        }

        // ------------------------------------------------------------------
        // 共通
        // ------------------------------------------------------------------

        private IconFeature? DecodeIcon(byte[]? png)
        {
            if (png is not { Length: > 0 })
            {
                return null;
            }

            using Mat image = Cv2.ImDecode(png, ImreadModes.Unchanged);
            IconFeature? feature = image.Empty() ? null : BoxScreenVision.ExtractIcon(image);
            if (feature is null)
            {
                _log("見本のアイコンから絵を取り出せなかったので、アイコンは使わずに探します。");
            }

            return feature;
        }

        private NavigationRunner CreateNavigationRunner() =>
            new(_controller, _copyLatestFrame, _analyzer, _settings.Navigation, _profile, _log);

        private void RequireAnalyzer(string what)
        {
            if (_analyzer is null)
            {
                throw new HatchStopException($"画面判定テンプレートが読み込めないため、{what}を判定できません。");
            }
        }

        private void RequireOcr(string what)
        {
            if (_ocr is not { IsAvailable: true })
            {
                throw new HatchStepException(
                    $"文字認識が使えないため、{what}ことができません。Windows の設定 → 時刻と言語 → 言語 → 日本語 → オプション で「光学式文字認識」を入れてください。");
            }
        }

        /// <summary>
        /// ボックスを開き、開いたときのボックスから R で 1 つずつ切りかえながら count 個のボックス名を読み、読んだ順の一覧にして返す。
        /// 開いたときのボックスが一覧の 1 番目になる（どこが最初かは画面から分からないため）。
        /// </summary>
        public List<string> ReadAllBoxNames(IReadOnlyList<string> known, int count, CancellationToken cancellationToken)
        {
            RequireOcr("ボックス名を読む");
            OpenBox(cancellationToken);
            MoveCursorForBoxName(cancellationToken);

            var names = new List<string>();
            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    Press(SwitchButton.R, 700, "次のボックスへ", cancellationToken);
                    MoveCursorForBoxName(cancellationToken);
                }

                string name = ReadStableBoxName(known, cancellationToken);
                if (name.Length == 0)
                {
                    name = i < known.Count ? known[i] : $"ボックス{i + 1}";
                    _log($"  {i + 1} 個目: 読めなかったので「{name}」にします。");
                }
                else
                {
                    _log($"  {i + 1} 個目: {name}");
                }

                names.Add(name);
            }

            return names;
        }

        /// <summary>
        /// 同じボックスを 3 回読み、一番多く読めた名前を返す（読めなければ空）。
        /// 今の一覧の名前と同じ（濁点などの読み違いを含む）と分かる行は、一覧の名前に置きかえて数える。
        /// </summary>
        private string ReadStableBoxName(IReadOnlyList<string> known, CancellationToken cancellationToken)
        {
            var counts = new Dictionary<string, (string Text, int Count)>();
            for (int attempt = 0; attempt < 3; attempt++)
            {
                using Mat frame = CaptureBase(cancellationToken);
                foreach (MapLabel label in _ocr!.Read(frame, BoxScreenVision.BoxNameArea))
                {
                    string text = label.Text.Trim();
                    int knownIndex = PokemonNameMatcher.FindBoxIndex(text, known);
                    if (knownIndex >= 0)
                    {
                        text = known[knownIndex];
                    }

                    string key = PokemonNameMatcher.Normalize(text);
                    if (key.Length == 0)
                    {
                        continue;
                    }

                    counts[key] = counts.TryGetValue(key, out var entry) ? (entry.Text, entry.Count + 1) : (text, 1);
                }

                Sleep(150, cancellationToken);
            }

            return counts.Values
                .OrderByDescending(entry => entry.Count)
                .ThenByDescending(entry => entry.Text.Length)
                .Select(entry => entry.Text)
                .FirstOrDefault() ?? string.Empty;
        }

        /// <summary>
        /// ボックス名を読み、一覧の何番目かを返す。文字認識は元の画像と明暗を反転した画像の両方で読むので、
        /// 読めた行を 1 つずつ一覧と比べる（つなげると「ボックス1 ホッワス1」のようになり一致しなくなる）。
        /// </summary>
        private (string Text, int Index) ReadBoxName(Mat baseBgr)
        {
            if (_ocr is not { IsAvailable: true })
            {
                return (string.Empty, -1);
            }

            List<string> texts = _ocr.Read(baseBgr, BoxScreenVision.BoxNameArea).Select(label => label.Text).ToList();
            (string Text, int Index) result = MatchBoxName(texts, Egg.BoxNames);
            if (_viewBox < 0 && result.Index >= 0)
            {
                // 今どのボックスを開いているか分からなかったときだけ、読めた名前で決める（ボタンを押した回数で数えるほうが確か）。
                _viewBox = result.Index;
            }

            return result;
        }

        public static (string Text, int Index) MatchBoxName(IReadOnlyList<string> texts, IReadOnlyList<string> boxNames)
        {
            foreach (string text in texts)
            {
                int index = PokemonNameMatcher.FindBoxIndex(text, boxNames);
                if (index >= 0)
                {
                    return (text, index);
                }
            }

            // 1 つの名前が 2 行に分かれて読めたときのため、つなげたものも比べる。
            string joined = string.Concat(texts);
            return (texts.Count == 0 ? string.Empty : string.Join(" / ", texts), PokemonNameMatcher.FindBoxIndex(joined, boxNames));
        }

        private string ReadText(Mat baseBgr, Rect area)
        {
            if (_ocr is not { IsAvailable: true })
            {
                return string.Empty;
            }

            return string.Join(" ", _ocr.Read(baseBgr, area).OrderBy(label => label.Bounds.Y).ThenBy(label => label.Bounds.X).Select(label => label.Text));
        }

        private void Confirm(string description, CancellationToken cancellationToken)
        {
            if (_confirm is not null && !_confirm(description, cancellationToken))
            {
                throw new HatchStopException($"「{description}」を送らなかったので、この工程を止めました。");
            }
        }

        /// <returns>ボタンを送ったか（確認で送らなかったときは false）。</returns>
        private bool Press(SwitchButton button, int waitAfterMilliseconds, string description, CancellationToken cancellationToken, bool confirm = true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string text = $"{button.ToDisplayName()}: {description}";
            if (confirm && _confirm is not null && !_confirm(text, cancellationToken))
            {
                _log($"[送らない] {text}");
                return false;
            }

            _controller.SendAutomaticReport(button.ToMask(), button.ToHat());
            OnButtonSent(button);
            try
            {
                Sleep(PressMilliseconds, cancellationToken);
            }
            finally
            {
                _controller.ReleaseAutomaticInputs();
            }

            Sleep(waitAfterMilliseconds, cancellationToken);
            return true;
        }

        private VisionResult Analyze(CancellationToken cancellationToken)
        {
            if (_analyzer is null)
            {
                return VisionResult.Unknown(DateTimeOffset.UtcNow);
            }

            using var packet = new FramePacket(WaitFrame(cancellationToken), DateTimeOffset.UtcNow);
            return _analyzer.Analyze(packet, cancellationToken);
        }

        private bool TryWaitScreen(Func<GameScreen, bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < timeout)
            {
                if (condition(Analyze(cancellationToken).Screen))
                {
                    return true;
                }

                Sleep(150, cancellationToken);
            }

            return false;
        }

        private void WaitScreen(Func<GameScreen, bool> condition, TimeSpan timeout, string failure, CancellationToken cancellationToken)
        {
            if (!TryWaitScreen(condition, timeout, cancellationToken))
            {
                throw new HatchStepException($"{failure}（最後の判定: {Analyze(cancellationToken).Screen}）");
            }
        }

        /// <summary>1280x720 にそろえた最新のフレーム（呼び出し側で Dispose する）。</summary>
        private Mat CaptureBase(CancellationToken cancellationToken)
        {
            using Mat frame = WaitFrame(cancellationToken);
            return BoxScreenVision.ToBase(frame);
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

            throw new HatchStopException("映像が届きません。キャプチャボードの接続を確認してください。");
        }

        private static void Sleep(int milliseconds, CancellationToken cancellationToken)
        {
            if (milliseconds > 0)
            {
                cancellationToken.WaitHandle.WaitOne(milliseconds);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        // ------------------------------------------------------------------
        // 判定だけ（Debug 画面用）
        // ------------------------------------------------------------------

        /// <summary>
        /// 今の画面で、各工程が使う判定をまとめて文字にする（ボタンは押さない）。
        /// </summary>
        public static string Inspect(Mat frame, IVisionAnalyzer? analyzer, IMapLabelReader? ocr, EggHatchSettings egg)
        {
            var lines = new List<string>();
            using Mat baseBgr = BoxScreenVision.ToBase(frame);
            if (analyzer is not null)
            {
                using var packet = new FramePacket(baseBgr.Clone(), DateTimeOffset.UtcNow);
                VisionResult result = analyzer.Analyze(packet, CancellationToken.None);
                lines.Add($"画面：{result.Screen}（一致度 {result.Confidence:F2}）" + (result.CursorIndex >= 0 ? $"　メニューのカーソル：{result.CursorIndex}" : ""));
            }
            else
            {
                lines.Add("画面：判定テンプレートが無いため判定できません");
            }

            bool canRead = ocr is { IsAvailable: true };
            string Read(Rect area) => canRead
                ? string.Join(" ", ocr!.Read(baseBgr, area).OrderBy(label => label.Bounds.Y).ThenBy(label => label.Bounds.X).Select(label => label.Text))
                : string.Empty;

            if (!canRead)
            {
                lines.Add("文字認識：使えません（日本語の光学式文字認識を入れてください）");
            }

            BoxPosition cursor = BoxScreenVision.DetectCursor(baseBgr, out double cursorScore);
            lines.Add($"ボックスのカーソル：{cursor}（黄色 {cursorScore:F2}）");
            if (canRead)
            {
                if (BoxScreenVision.CanReadBoxName(cursor))
                {
                    (string boxText, int boxIndex) = MatchBoxName(
                        ocr!.Read(baseBgr, BoxScreenVision.BoxNameArea).Select(label => label.Text).ToList(), egg.BoxNames);
                    lines.Add($"ボックス名：{PokemonNameMatcher.Display(boxText)}" + (boxIndex >= 0 ? $"（{boxIndex + 1} 番目）" : "（一覧に無い）"));
                }
                else
                {
                    lines.Add("ボックス名：読みません（カーソルがボックス名か 1 段目にあり、文字が隠れるため）");
                }
                string nickname = Read(BoxScreenVision.NicknameArea);
                string species = Read(BoxScreenVision.SpeciesArea);
                lines.Add($"右上の名前：{PokemonNameMatcher.Display(nickname)} / {PokemonNameMatcher.Display(species)}");
                foreach ((string label, string name) in new[] { ("親1", egg.Parent1.PokemonName), ("親2", egg.Parent2.PokemonName), ("タマゴ", EggName) })
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        lines.Add($"　{label}「{name}」と一致：{(IsName(nickname, species, name) ? "はい" : "いいえ")}");
                    }
                }
            }

            if (canRead)
            {
                string abilityLabel = Read(BoxScreenVision.AbilityLabelArea);
                lines.Add(PokemonNameMatcher.Matches(abilityLabel, "とくせい")
                    ? $"特性：{PokemonNameMatcher.Display(Read(BoxScreenVision.AbilityArea))}（孵化用は「{egg.Steps.HatcherAbility}」）"
                    : "特性：右の欄に出ていません（ジャッジやポケモンの絵の表示なら＋でステータスへ切りかえ）");
                lines.Add($"レストランの料理名：{PokemonNameMatcher.Display(Read(DishTitleArea))}　食事パワー：{PokemonNameMatcher.Display(Read(DishPowerArea))}");
                lines.Add($"食事の画面の食事パワー：{PokemonNameMatcher.Display(Read(MealPowerArea))}");
            }

            HatchStepSettings s = egg.Steps;
            double shiny = BoxScreenVision.ShinyMarkScore(baseBgr, new Rect(s.ShinyMarkX, s.ShinyMarkY, s.ShinyMarkWidth, s.ShinyMarkHeight));
            lines.Add($"色違いマーク：{shiny:F3}（しきい値 {s.ShinyMarkThreshold:F3} → {(shiny >= s.ShinyMarkThreshold ? "色違い候補" : "通常")}）");

            string party = string.Concat(Enumerable.Range(0, BoxScreenVision.PartyCount)
                .Select(i => BoxScreenVision.IsOccupied(baseBgr, BoxPosition.PartySlot(i)) ? "■" : "□"));
            int occupied = BoxScreenVision.AllPositions().Count(position => position.Area == BoxArea.Box && BoxScreenVision.IsOccupied(baseBgr, position));
            lines.Add($"ポケモンのいる欄：手持ち {party}　ボックス {occupied}/30 マス（ボックス画面のとき）");

            if (canRead)
            {
                lines.Add($"会話：{PokemonNameMatcher.Display(Read(DialogArea))}");
            }

            return string.Join("\n", lines);
        }
    }
}
