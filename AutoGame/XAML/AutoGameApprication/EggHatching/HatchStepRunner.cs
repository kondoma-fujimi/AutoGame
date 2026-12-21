using System.Diagnostics;
using AutoGameApprication.Automation;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using AutoGameApprication.Navigation;
using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    /// <summary>工程を続けられないとき（画面が想定と違う、ポケモンが見つからないなど）。</summary>
    public class HatchStepException : Exception
    {
        public HatchStepException(string message) : base(message)
        {
        }
    }

    /// <summary>色違い候補を見つけたので止めたとき。</summary>
    public sealed class ShinyFoundException : HatchStepException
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
    public sealed class HatchStepRunner
    {
        /// <summary>タマゴを選んだときに右上に出る名前。</summary>
        public const string EggName = "タマゴ";

        /// <summary>会話の文字（「おや？」「うまれた」など）を読む範囲。</summary>
        public static readonly Rect DialogArea = new(150, 530, 980, 170);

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

        /// <summary>この実行で孵化させて確認した数。</summary>
        public int HatchedTotal { get; private set; }

        private EggHatchSettings Egg => _settings.EggHatch;
        private HatchStepSettings S => _settings.EggHatch.Steps;

        public static string DisplayName(GameState state) => state switch
        {
            GameState.GatherParents => "親1・親2を手持ちに加える",
            GameState.GetEggPower => "卵パワーを得る（レストラン）",
            GameState.StartPicnic => "ピクニックを始める",
            GameState.WaitEggGeneration => "タマゴができるのを待つ",
            GameState.SetupParty => "手持ちを整理する（親をボックスへ）",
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
                    if (MoveEggsToParty(cancellationToken) == 0)
                    {
                        throw new HatchStepException($"ボックス{S.EggBox}にタマゴが見つかりません。タマゴのボックスの設定を確認してください。");
                    }

                    return GameState.Hatching;
                case GameState.Hatching:
                    Hatch(cancellationToken);
                    return GameState.CheckShiny;
                case GameState.CheckShiny:
                    CheckShiny(cancellationToken);
                    if (HatchedTotal >= Egg.DesiredCount)
                    {
                        _log($"欲しい数（{Egg.DesiredCount}）に達しました（この実行で {HatchedTotal}）。");
                        return GameState.Completed;
                    }

                    return GameState.RefillEgg;
                case GameState.RefillEgg:
                    if (MoveEggsToParty(cancellationToken) > 0)
                    {
                        return GameState.Hatching;
                    }

                    _log("タマゴが無くなったので、親を手持ちに加えるところからやり直します。");
                    CloseToField(cancellationToken);
                    return GameState.GatherParents;
                default:
                    throw new HatchStepException($"{step} は実行できる工程ではありません。");
            }
        }

        // ------------------------------------------------------------------
        // 1. 親1・親2を手持ちに加える
        // ------------------------------------------------------------------

        private void GatherParents(CancellationToken cancellationToken)
        {
            RequireOcr("ボックスの親を名前で探す");
            var parents = new[]
            {
                (Label: "親1", Selection: Egg.Parent1, Slot: S.Parent1PartySlot - 1, Icon: S.Parent1IconPng),
                (Label: "親2", Selection: Egg.Parent2, Slot: S.Parent2PartySlot - 1, Icon: S.Parent2IconPng)
            };
            foreach (var parent in parents)
            {
                if (string.IsNullOrWhiteSpace(parent.Selection.PokemonName))
                {
                    throw new HatchStepException($"{parent.Label}のポケモンが決まっていません。孵化メニューかこの画面の設定で選んでください。");
                }
            }

            if (parents[0].Slot == parents[1].Slot)
            {
                throw new HatchStepException("親1と親2を入れる手持ちの位置が同じです。別の位置にしてください。");
            }

            OpenBox(cancellationToken);
            var settledSlots = new HashSet<int>();
            // 親1を探している途中で見かけた親2の場所（親2を探すときに、まずそこを確かめる）。
            var spotted = new Dictionary<string, (int Box, BoxPosition Cell)>();
            for (int index = 0; index < parents.Length; index++)
            {
                var parent = parents[index];
                string name = parent.Selection.PokemonName;
                using IconFeature? icon = DecodeIcon(parent.Icon);
                var watch = parents.Skip(index + 1)
                    .Where(other => !PokemonNameMatcher.Normalize(other.Selection.PokemonName).Equals(PokemonNameMatcher.Normalize(name), StringComparison.Ordinal))
                    .Select(other => (other.Label, other.Selection.PokemonName))
                    .ToList();

                int box = -1;
                BoxPosition cell = BoxPosition.None;
                if (spotted.TryGetValue(parent.Label, out var seen))
                {
                    GoToBox(seen.Box, cancellationToken);
                    (string seenNickname, string seenSpecies) = ReadSelectedName(seen.Cell, cancellationToken);
                    if (IsName(seenNickname, seenSpecies, name))
                    {
                        (box, cell) = seen;
                        _log($"{parent.Label}「{name}」は、さっき見かけた{BoxName(box)}の{cell}にいました。");
                    }
                    else
                    {
                        _log($"さっき見かけた{BoxName(seen.Box)}の{seen.Cell}に{parent.Label}がいなくなっていたので、探し直します。");
                    }
                }

                // ボックスの中を隅々まで探す。手持ちは、ボックスのどこにもいなかったときだけ確かめる（前回の続きで手持ちに残っている場合）。
                if (!cell.IsValid)
                {
                    (box, cell) = SearchBoxes(parent.Label, parent.Selection, icon, watch, spotted, cancellationToken);
                }

                if (cell.IsValid)
                {
                    _log($"{parent.Label}「{name}」を{BoxName(box)}の{cell}で見つけました。手持ち{parent.Slot + 1}へ移します。");
                    MovePokemon(cell, BoxPosition.PartySlot(parent.Slot), cancellationToken);
                }
                else
                {
                    _log($"{parent.Label}「{name}」がボックスにいないので、手持ちを確かめます。");
                    int inParty = FindInParty(name, settledSlots, cancellationToken);
                    if (inParty < 0)
                    {
                        throw new HatchStepException(
                            $"{parent.Label}「{name}」がボックスにも手持ちにも見つかりません。" +
                            (S.SearchAllBoxes ? "" : "ほかのボックスも探すときは「全部のボックスを探す」をオンにしてください。"));
                    }

                    if (inParty == parent.Slot)
                    {
                        _log($"{parent.Label}「{name}」は手持ち{parent.Slot + 1}にいます。");
                    }
                    else
                    {
                        _log($"{parent.Label}「{name}」は手持ち{inParty + 1}にいるので、手持ち{parent.Slot + 1}へ入れかえます。");
                        MovePokemon(BoxPosition.PartySlot(inParty), BoxPosition.PartySlot(parent.Slot), cancellationToken);
                    }
                }

                (string nickname, string species) = ReadSelectedName(BoxPosition.PartySlot(parent.Slot), cancellationToken);
                if (!IsName(nickname, species, name))
                {
                    throw new HatchStepException(
                        $"手持ち{parent.Slot + 1}に{parent.Label}「{name}」を入れられませんでした（右上の名前: {PokemonNameMatcher.Display(nickname)} / {PokemonNameMatcher.Display(species)}）。");
                }

                settledSlots.Add(parent.Slot);
            }

            _log("親1・親2を手持ちに加えました。");
            CloseToField(cancellationToken);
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

        /// <summary>指定のボックス（と、設定によってはほかのボックス）から名前の一致するポケモンを探す。</summary>
        private (int Box, BoxPosition Cell) SearchBoxes(
            string label,
            PokemonBoxSelection parent,
            IconFeature? icon,
            IReadOnlyList<(string Label, string Name)> watch,
            IDictionary<string, (int Box, BoxPosition Cell)> spotted,
            CancellationToken cancellationToken)
        {
            var boxes = new List<int>();
            if (parent.BoxIndex >= 0 && parent.BoxIndex < BoxCount)
            {
                boxes.Add(parent.BoxIndex);
            }

            if (S.SearchAllBoxes || boxes.Count == 0)
            {
                boxes.AddRange(Enumerable.Range(0, BoxCount).Where(index => !boxes.Contains(index)));
            }

            foreach (int box in boxes)
            {
                GoToBox(box, cancellationToken);
                BoxPosition cell = FindInBox(parent.PokemonName, icon, box, watch, spotted, cancellationToken);
                if (cell.IsValid)
                {
                    return (box, cell);
                }

                _log($"{BoxName(box)}には{label}「{parent.PokemonName}」がいませんでした。");
            }

            return (-1, BoxPosition.None);
        }

        /// <summary>
        /// 今のボックスのポケモンを全部順に選び、右上の名前が一致するマスを返す。無ければ None。
        /// 見本のアイコンがあれば、アイコンが似ているマスから先に確かめる（全部のマスを確かめるのは同じ）。
        /// </summary>
        private BoxPosition FindInBox(
            string name,
            IconFeature? icon,
            int box,
            IReadOnlyList<(string Label, string Name)> watch,
            IDictionary<string, (int Box, BoxPosition Cell)> spotted,
            CancellationToken cancellationToken)
        {
            List<BoxPosition> cells = OccupiedCells(cancellationToken);
            if (icon is not null && cells.Count > 1)
            {
                using Mat frame = CaptureBase(cancellationToken);
                var scored = cells.Select(cell => (Cell: cell, Score: BoxScreenVision.IconSimilarity(frame, cell, icon)))
                    .OrderByDescending(item => item.Score)
                    .ToList();
                cells = scored.Select(item => item.Cell).ToList();
                _log("見本のアイコンに似ている順: " + string.Join("、", scored.Take(3).Select(item => $"{item.Cell}（{item.Score:F2}）")));
            }

            _log($"ポケモンのいるマス {cells.Count} 個を確かめます。");
            foreach (BoxPosition cell in cells)
            {
                (string nickname, string species) = ReadSelectedName(cell, cancellationToken);
                _log($"  {cell}: {PokemonNameMatcher.Display(nickname)} / {PokemonNameMatcher.Display(species)}");
                if (IsName(nickname, species, name))
                {
                    return cell;
                }

                // 今探していない親（親1を探しているときの親2）も同時に判定し、場所を覚えておく。
                foreach ((string otherLabel, string otherName) in watch)
                {
                    if (!spotted.ContainsKey(otherLabel) && IsName(nickname, species, otherName))
                    {
                        spotted[otherLabel] = (box, cell);
                        _log($"  → {otherLabel}「{otherName}」を見つけました。{otherLabel}を入れるときにここを使います。");
                    }
                }
            }

            return BoxPosition.None;
        }

        // ------------------------------------------------------------------
        // 2. 卵パワーを得る
        // ------------------------------------------------------------------

        private void GetEggPower(CancellationToken cancellationToken)
        {
            RequireAnalyzer("レストランのメニュー画面");
            if (!string.IsNullOrWhiteSpace(S.RestaurantDestination))
            {
                MapDestination destination = _settings.Navigation.FindDestination(S.RestaurantDestination)
                    ?? throw new HatchStepException($"キャラクター移動に目的地「{S.RestaurantDestination}」がありません。");
                Confirm($"「{destination.Name}」へ移動する（そらをとぶ・着いた後のルート）", cancellationToken);
                CreateNavigationRunner().GoTo(destination, cancellationToken);
            }

            _log("店員に話しかけて、メニューが出るまで A を押します。");
            var clock = Stopwatch.StartNew();
            while (Analyze(cancellationToken).Screen != GameScreen.RestaurantMenu)
            {
                if (clock.Elapsed.TotalSeconds > S.RestaurantMenuTimeoutSeconds)
                {
                    throw new HatchStepException("レストランのメニューが出ません。店員の前に立っているか確認してください。");
                }

                Press(SwitchButton.A, 700, "話しかける / 会話を送る", cancellationToken);
            }

            SelectCursorItem(GameScreen.RestaurantMenu, S.DishIndex, "料理", cancellationToken);
            Press(SwitchButton.A, 1000, $"{S.DishIndex + 1} 番目の料理を注文する", cancellationToken);

            _log($"食事の会話を {S.EatingSeconds} 秒間 A で送ります。");
            clock.Restart();
            while (clock.Elapsed.TotalSeconds < S.EatingSeconds)
            {
                Press(SwitchButton.A, 700, "会話を送る", cancellationToken);
            }

            for (int i = 0; i < 3; i++)
            {
                Press(SwitchButton.B, 500, "会話を閉じる", cancellationToken);
            }

            // 卵パワーの表示はまだ判定できないので、時間どおりに進める。
            _log("卵パワーを得ました（パワーの表示はまだ判定していません）。");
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

            OpenMainMenu(cancellationToken);
            SelectCursorItem(GameScreen.MainMenu, S.MenuPicnicIndex, "メニュー", cancellationToken);
            Press(SwitchButton.A, S.ButtonWaitMilliseconds, "ピクニックを選ぶ", cancellationToken);
            WaitScreen(screen => screen == GameScreen.Picnic, TimeSpan.FromSeconds(S.PicnicStartTimeoutSeconds),
                "ピクニック画面になりません。ピクニックができる場所か確認してください。", cancellationToken);
            _log("ピクニックを始めました。");
        }

        // ------------------------------------------------------------------
        // 4. タマゴができるのを待つ
        // ------------------------------------------------------------------

        private void WaitEggGeneration(CancellationToken cancellationToken)
        {
            RequireAnalyzer("ピクニック画面");
            for (int cycle = 1; cycle <= S.BasketCycles; cycle++)
            {
                EnsurePicnic("待つ前", cancellationToken);
                var wait = TimeSpan.FromMinutes(Math.Max(0, S.EggWaitMinutes));
                _log($"[{cycle}/{S.BasketCycles}] {wait.TotalMinutes:0.#} 分待ちます（ピクニック画面のままか 5 秒ごとに確かめます）。");
                var clock = Stopwatch.StartNew();
                TimeSpan nextReport = TimeSpan.FromMinutes(1);
                while (clock.Elapsed < wait)
                {
                    Sleep((int)Math.Min(5000, Math.Max(0, (wait - clock.Elapsed).TotalMilliseconds)), cancellationToken);
                    EnsurePicnic("待っている間", cancellationToken);
                    if (clock.Elapsed >= nextReport && clock.Elapsed < wait)
                    {
                        _log($"  あと {(wait - clock.Elapsed).TotalMinutes:0.#} 分");
                        nextReport += TimeSpan.FromMinutes(1);
                    }
                }

                if (!string.IsNullOrWhiteSpace(S.BasketRoute))
                {
                    MovementRoute route = _settings.Navigation.FindRoute(S.BasketRoute)
                        ?? throw new HatchStepException($"キャラクター移動にルート「{S.BasketRoute}」がありません。");
                    Confirm($"ルート「{route.Name}」でバスケットの前へ歩く", cancellationToken);
                    CreateNavigationRunner().PlayRoute(route, cancellationToken);
                }

                _log("バスケットを調べてタマゴを受け取ります。");
                for (int i = 0; i < S.BasketAPresses; i++)
                {
                    Press(SwitchButton.A, 800, $"バスケットを調べる / 会話を送る（{i + 1}/{S.BasketAPresses}）", cancellationToken);
                }

                for (int i = 0; i < 3; i++)
                {
                    Press(SwitchButton.B, 500, "会話を閉じる", cancellationToken);
                }
            }

            EnsurePicnic("受け取った後", cancellationToken);
        }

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

        private void SetupParty(CancellationToken cancellationToken)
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
                if (box < 0 || box >= BoxCount)
                {
                    throw new HatchStepException($"{parent.Label}を戻すボックスが決まっていません。孵化メニューで親のボックスを選ぶか、戻すボックスを設定してください。");
                }

                GoToBox(box, cancellationToken);
                BoxPosition empty = EmptyCells(cancellationToken).FirstOrDefault(BoxPosition.None);
                if (!empty.IsValid)
                {
                    throw new HatchStepException($"{BoxName(box)}に空きがないため、{parent.Label}を戻せません。");
                }

                _log($"{parent.Label}「{parent.Selection.PokemonName}」を{BoxName(box)}の{empty}へ戻します。");
                MovePokemon(BoxPosition.PartySlot(parent.Slot), empty, cancellationToken);
            }

            _log("手持ちを整理しました。");
        }

        // ------------------------------------------------------------------
        // 6. 孵化の準備 / 9. タマゴの補充
        // ------------------------------------------------------------------

        /// <summary>タマゴのボックスからタマゴを探して手持ちへ移す。移した数を返す。</summary>
        private int MoveEggsToParty(CancellationToken cancellationToken)
        {
            RequireOcr("タマゴを名前で確かめる");
            OpenBox(cancellationToken);
            int box = S.EggBox - 1;
            GoToBox(box, cancellationToken);

            int wanted = Math.Min(S.EggsPerBatch, BoxScreenVision.PartyCount - (S.EggFirstPartySlot - 1));
            var eggs = new List<BoxPosition>();
            foreach (BoxPosition cell in OccupiedCells(cancellationToken))
            {
                (string nickname, string species) = ReadSelectedName(cell, cancellationToken);
                if (IsName(nickname, species, EggName))
                {
                    eggs.Add(cell);
                    if (eggs.Count >= wanted)
                    {
                        break;
                    }
                }
            }

            _log($"{BoxName(box)}でタマゴを {eggs.Count} 個見つけました。");
            for (int i = 0; i < eggs.Count; i++)
            {
                int slot = S.EggFirstPartySlot - 1 + i;
                _log($"タマゴ（{eggs[i]}）を手持ち{slot + 1}へ移します。");
                MovePokemon(eggs[i], BoxPosition.PartySlot(slot), cancellationToken);
            }

            EggsInParty = eggs.Count;
            if (eggs.Count > 0)
            {
                CloseToField(cancellationToken);
            }

            return eggs.Count;
        }

        // ------------------------------------------------------------------
        // 7. 孵化（走り回る）
        // ------------------------------------------------------------------

        private void Hatch(CancellationToken cancellationToken)
        {
            RequireOcr("「うまれた」の会話を読んで孵化を数える");
            if (_analyzer is not null && Analyze(cancellationToken).Screen == GameScreen.Picnic)
            {
                Press(S.PicnicQuitButton, 3000, "ピクニックを終わる", cancellationToken);
            }

            CloseToField(cancellationToken);
            int expected = EggsInParty > 0 ? EggsInParty : S.EggsPerBatch;
            var timeout = TimeSpan.FromMinutes(Math.Max(0.1, S.HatchTimeoutMinutes));
            Confirm($"ぐるぐる走ってタマゴ {expected} 個の孵化を待つ（最大 {timeout.TotalMinutes:0.#} 分）", cancellationToken);
            _log($"タマゴ {expected} 個が孵るまで走り回ります（最大 {timeout.TotalMinutes:0.#} 分）。");

            int hatched = 0;
            var clock = Stopwatch.StartNew();
            var dialogClock = Stopwatch.StartNew();
            double angle = 0;
            try
            {
                while (hatched < expected)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (clock.Elapsed > timeout)
                    {
                        throw new HatchStepException($"{timeout.TotalMinutes:0.#} 分走っても {expected} 個中 {hatched} 個しか孵りませんでした。");
                    }

                    byte x = (byte)Math.Clamp(128 + Math.Round(127 * Math.Cos(angle)), 0, 255);
                    byte y = (byte)Math.Clamp(128 + Math.Round(127 * Math.Sin(angle)), 0, 255);
                    _controller.SendAutomaticReport(0, leftX: x, leftY: y);
                    angle += Math.PI / 8;
                    Sleep(S.CircleStepMilliseconds, cancellationToken);

                    if (dialogClock.ElapsedMilliseconds < S.DialogCheckMilliseconds)
                    {
                        continue;
                    }

                    dialogClock.Restart();
                    string text = ReadDialog(cancellationToken);
                    if (text.Contains("うまれた", StringComparison.Ordinal) || text.Contains("生まれた", StringComparison.Ordinal))
                    {
                        hatched++;
                        _log($"孵化しました（{hatched}/{expected}）: {text}");
                        _controller.ReleaseAutomaticInputs();
                        AdvanceDialog(cancellationToken);
                    }
                    else if (text.Contains("おや", StringComparison.Ordinal))
                    {
                        _log($"孵化が始まりました: {text}");
                        _controller.ReleaseAutomaticInputs();
                        Press(SwitchButton.A, 800, "「おや？」を送る", cancellationToken, confirm: false);
                    }
                }
            }
            finally
            {
                _controller.ReleaseAutomaticInputs();
            }

            _log($"タマゴ {hatched} 個が孵りました。");
        }

        /// <summary>「うまれた」の会話が消えるまで A で送る。</summary>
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

        private string ReadDialog(CancellationToken cancellationToken)
        {
            using Mat frame = CaptureBase(cancellationToken);
            return ReadText(frame, DialogArea);
        }

        // ------------------------------------------------------------------
        // 8. 色違いの確認
        // ------------------------------------------------------------------

        private void CheckShiny(CancellationToken cancellationToken)
        {
            OpenBox(cancellationToken);
            int count = EggsInParty > 0 ? EggsInParty : S.EggsPerBatch;
            Rect shinyArea = new(S.ShinyMarkX, S.ShinyMarkY, S.ShinyMarkWidth, S.ShinyMarkHeight);
            var hatched = new List<int>();
            for (int i = 0; i < count; i++)
            {
                int slot = S.EggFirstPartySlot - 1 + i;
                if (slot >= BoxScreenVision.PartyCount)
                {
                    break;
                }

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
                if (IsName(nickname, species, EggName))
                {
                    _log($"手持ち{slot + 1}はまだタマゴです。");
                    continue;
                }

                double score = BoxScreenVision.ShinyMarkScore(frame, shinyArea);
                bool shiny = score >= S.ShinyMarkThreshold;
                _log($"手持ち{slot + 1}: {PokemonNameMatcher.Display(nickname)}　色違いマーク {score:F3}（しきい値 {S.ShinyMarkThreshold:F3}）{(shiny ? " → 色違い候補！" : "")}");
                if (shiny)
                {
                    throw new ShinyFoundException($"手持ち{slot + 1}に色違い候補（{PokemonNameMatcher.Display(nickname)}）が見つかりました。安全のため止めます。");
                }

                hatched.Add(slot);
            }

            HatchedTotal += hatched.Count;
            _log($"色違いはいませんでした（今回 {hatched.Count} 匹、この実行で {HatchedTotal} 匹）。");
            EggsInParty = -1;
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

            GoToBox(box, cancellationToken);
            List<BoxPosition> empty = EmptyCells(cancellationToken).ToList();
            for (int i = 0; i < hatched.Count; i++)
            {
                if (i >= empty.Count)
                {
                    throw new HatchStepException($"{BoxName(box)}に空きが足りないため、孵ったポケモンを全部は移せませんでした。");
                }

                _log($"手持ち{hatched[i] + 1}を{BoxName(box)}の{empty[i]}へ移します。");
                MovePokemon(BoxPosition.PartySlot(hatched[i]), empty[i], cancellationToken);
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

        private void OpenBox(CancellationToken cancellationToken)
        {
            RequireAnalyzer("メニュー・ボックス画面");
            if (Analyze(cancellationToken).Screen == GameScreen.Box)
            {
                return;
            }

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
            for (int attempt = 0; attempt < BoxCount * 2 + 12; attempt++)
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
                if (current == target)
                {
                    return;
                }

                SwitchButton button;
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
                        throw new HatchStepException(
                            $"ボックス名「{PokemonNameMatcher.Display(text)}」がボックス名の一覧にありません。孵化メニューの「編集」でゲームのボックス名に合わせてください。");
                    }

                    button = SwitchButton.R;
                }
                else
                {
                    int forward = ((target - current) % BoxCount + BoxCount) % BoxCount;
                    button = forward <= BoxCount / 2 ? SwitchButton.R : SwitchButton.L;
                }

                Press(button, 700, $"ボックスを切りかえる（今: {PokemonNameMatcher.Display(text)} → {BoxName(target)}）", cancellationToken);
            }

            throw new HatchStepException($"{BoxName(target)}に切りかえられませんでした。");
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
            MoveCursor(from, cancellationToken);
            Press(S.GrabButton, S.ButtonWaitMilliseconds, $"{from} のポケモンをつかむ", cancellationToken);
            MoveCursor(to, cancellationToken);
            Press(S.DropButton, S.ButtonWaitMilliseconds + 300, $"{to} に置く", cancellationToken);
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

        private static bool IsName(string nickname, string species, string name) =>
            PokemonNameMatcher.Matches(nickname, name) || PokemonNameMatcher.Matches(species, name);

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
                throw new HatchStepException($"画面判定テンプレートが読み込めないため、{what}を判定できません。");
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
        /// ボックスを開き、R で 1 つずつ切りかえながらボックス名を読んで、ボックス1 から順の一覧にして返す。
        /// 最初に読んだ名前にもう一度戻ったら 1 周したとみなす。
        /// 開いたときのボックスが何番目かは、今の一覧（known）と同じ名前があればそれで合わせる。無ければ最初のボックスをボックス1 とみなす。
        /// </summary>
        public List<string> ReadAllBoxNames(IReadOnlyList<string> known, CancellationToken cancellationToken)
        {
            const int MaxBoxes = 40;
            RequireOcr("ボックス名を読む");
            OpenBox(cancellationToken);
            MoveCursorForBoxName(cancellationToken);

            var names = new List<string>();
            for (int i = 0; i < MaxBoxes; i++)
            {
                string name = ReadStableBoxName(known, cancellationToken);
                if (i > 0 && name.Length > 0 &&
                    PokemonNameMatcher.Normalize(name) == PokemonNameMatcher.Normalize(names[0]))
                {
                    break;
                }

                _log($"  {i + 1} 個目: {PokemonNameMatcher.Display(name)}");
                names.Add(name);
                Press(SwitchButton.R, 700, "次のボックスへ", cancellationToken);
                MoveCursorForBoxName(cancellationToken);
            }

            // 開いたときのボックスがボックス何番目だったかを、今の一覧と同じ名前から求めて並べ直す。
            int offset = 0;
            for (int i = 0; i < names.Count; i++)
            {
                int index = PokemonNameMatcher.FindBoxIndex(names[i], known);
                if (index >= 0 && index < names.Count)
                {
                    offset = ((index - i) % names.Count + names.Count) % names.Count;
                    _log($"「{names[i]}」が今の一覧の {index + 1} 番目と同じなので、それに合わせて並べます。");
                    break;
                }
            }

            var ordered = new string[names.Count];
            for (int i = 0; i < names.Count; i++)
            {
                string name = names[i].Length > 0 ? names[i] : $"ボックス{(i + offset) % names.Count + 1}";
                ordered[(i + offset) % names.Count] = name;
            }

            return ordered.ToList();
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
            return MatchBoxName(texts, Egg.BoxNames);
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
                throw new HatchStepException($"「{description}」を送らなかったので、この工程を止めました。");
            }
        }

        private void Press(SwitchButton button, int waitAfterMilliseconds, string description, CancellationToken cancellationToken, bool confirm = true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string text = $"{button.ToDisplayName()}: {description}";
            if (confirm && _confirm is not null && !_confirm(text, cancellationToken))
            {
                _log($"[送らない] {text}");
                return;
            }

            _controller.SendAutomaticReport(button.ToMask(), button.ToHat());
            try
            {
                Sleep(PressMilliseconds, cancellationToken);
            }
            finally
            {
                _controller.ReleaseAutomaticInputs();
            }

            Sleep(waitAfterMilliseconds, cancellationToken);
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

            throw new HatchStepException("映像が届きません。キャプチャボードの接続を確認してください。");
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
