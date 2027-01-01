using System.Diagnostics;
using System.Text.RegularExpressions;
using AutoGameApprication.Automation.Vision;
using AutoGameApprication.Controller;
using OpenCvSharp;

namespace AutoGameApprication.EggHatching
{
    /// <summary>親をポケモン HOME から持ってきて、ゲームを起動し直したところ。町へ移動するところから続ける。</summary>
    internal sealed class BroughtFromHomeException : Exception
    {
    }

    // 親がゲームのボックスにいない時に、ポケモン HOME から 1 匹だけ持ってくる。
    // レポートを書く → ゲームを終わる → HOME で探して空いているマスへ移す → 記録して終わる → ゲームを起動し直す、までを続けて行う。
    // 画面の文字を確かめられなければ、次のボタンを押さずに止まる。HOME は「記録して終わる」まで、移したことを保存しない。
    public sealed partial class HatchStepRunner
    {
        private const int ListPressWait = 200;
        private const int MaxListRows = 150;
        private const int MaxCandidates = 90;

        /// <summary>ゲームに引き出せない子だった時に、HOME を開き直してほかの子を試す回数。</summary>
        private const int MaxHomeTries = 3;

        /// <summary>HOME から持ってきた子を置いた所（ボールのアイコンを覚えるため）。</summary>
        private (string Name, int Box, BoxPosition Cell, string? Ball)? _homeArrival;

        /// <summary>この実行で、HOME を探した親（同じ親を何度も探しに行かない）。</summary>
        private readonly HashSet<string> _searchedInHome = new();

        /// <summary>HOME にいたが、印があって使えなかった子のわけ。</summary>
        private readonly HashSet<string> _blockedInHome = new();

        /// <summary>
        /// 親を HOME から持ってくる。持ってきたら BroughtFromHomeException、HOME にもいなければ ParentNotFoundException を投げる。
        /// ユーザーが決まっていない時や、もう HOME を探した親の時は、何もせずに戻る。
        /// </summary>
        private void BringParentFromHome(ParentTarget parent, CancellationToken cancellationToken)
        {
            ConsoleUserSettings users = ConsoleUserSettings.Load();
            string homeUser = users.UserOf(ConsoleUserSettings.HomeSoftware);
            string gameUser = users.UserOf(users.Game);
            if (homeUser.Length == 0 || gameUser.Length == 0)
            {
                _log($"HOME か{users.Game}のユーザーが決まっていないので、HOME は探しません（Discord の「/ユーザー」か、設定の画面で決められます）。");
                return;
            }

            if (parent.RequiredLanguage != NameLanguage.Unknown || HomeScreen.InitialIndex(parent.Name) < 0 || !_searchedInHome.Add(parent.Describe))
            {
                return;
            }

            CloseToField(cancellationToken);
            _log($"{parent.Label}「{parent.Describe}」がボックスにいないので、レポートを書いてから、ポケモン HOME を探します。");
            WriteReportOrStop(cancellationToken);
            bool moved = false;
            var refused = new HashSet<int>();
            _blockedInHome.Clear();
            try
            {
                s_outOfGame = true;
                QuitSoftware(users.Game, cancellationToken);
                for (bool found = true; found && !moved && refused.Count < MaxHomeTries;)
                {
                    using Mat linkedIcon = StartSoftware(ConsoleUserSettings.HomeSoftware, homeUser, gameUser, cancellationToken);
                    OpenHomeBoxes(users.Game, linkedIcon, cancellationToken);
                    found = SelectInHome(parent, refused, cancellationToken, out int index, out string? ball);
                    moved = found && MoveToGame(parent, ball, cancellationToken);
                    if (found && !moved)
                    {
                        refused.Add(index);
                    }

                    LeaveHome(save: moved, cancellationToken);
                    QuitSoftware(ConsoleUserSettings.HomeSoftware, cancellationToken);
                }

                StartSoftware(users.Game, gameUser, null, cancellationToken).Dispose();
                WaitHome(HomeScreen.GameTitle, "PRESS", 120, $"{users.Game}のタイトル", cancellationToken);
                if (!StartFromTitle(cancellationToken))
                {
                    throw new HatchStopException($"{users.Game}を起動し直しましたが、フィールドの画面になりません。");
                }

                s_outOfGame = false;
            }
            catch (HatchStepException exception) when (exception is not ParentNotFoundException)
            {
                throw new HatchStopException($"ポケモン HOME から持ってくる途中で止まりました。{exception.Message}");
            }

            Sleep(2000, cancellationToken);
            if (!moved && refused.Count > 0)
            {
                throw new ParentNotFoundException($"ポケモン HOME の「{parent.Describe}」は、{users.Game}に引き出せないポケモンでした（{refused.Count} 匹試しました）。HOME では何も動かしていません。ゲームは起動し直してあります。");
            }

            if (!moved && _blockedInHome.Count > 0)
            {
                throw new ParentNotFoundException($"ポケモン HOME に使える「{parent.Describe}」はいませんでした（HOME にいるのは、{string.Join("、", _blockedInHome)}ポケモンだけです）。HOME では何も動かしていません。ゲームは起動し直してあります。");
            }

            if (!moved)
            {
                throw new ParentNotFoundException($"「{parent.Describe}」は、ゲームのボックスにもポケモン HOME にもいませんでした。ゲームは起動し直してあります。");
            }

            _parentSearchMisses = 0;
            _log($"ポケモン HOME から「{parent.Describe}」を持ってきました。町へ移動するところから続けます。");
            throw new BroughtFromHomeException();
        }

        /// <summary>
        /// HOME へ行くためにゲームを終わらせてから、まだフィールドに戻っていないか。レポートを書いた後にだけ true にする。
        /// 次に始めるのは別の実行（フィールドの色違い探しのこともある）なので、アプリの中で 1 つだけ持つ。
        /// </summary>
        private static volatile bool s_outOfGame;

        /// <summary>
        /// HOME の途中で止まっていたら、HOME を記録せずに閉じて、ゲームを起動し直し、フィールドに出す。
        /// 終わらせるのは HOME だけ。ゲームが動いていれば（人が戻した時など）、終わらせずに続きへ戻る。
        /// </summary>
        private void ReturnToGameIfNeeded(CancellationToken cancellationToken)
        {
            if (!s_outOfGame)
            {
                return;
            }

            if (!WaitBrightField(1500, cancellationToken))
            {
                ConsoleUserSettings users = ConsoleUserSettings.Load();
                _log($"HOME の途中で止まっていたので、記録せずに閉じて、{users.Game}へ戻ります。");
                Press(SwitchButton.Home, 2000, "本体のホーム画面を開く", cancellationToken);
                bool isGame = HomeText(HomeScreen.SoftwareName, cancellationToken).Contains(HomeScreen.Key(users.Game), StringComparison.Ordinal);
                Press(SwitchButton.X, 1500, "ソフトが動いているか確かめる", cancellationToken);
                bool running = HomeText(HomeScreen.CloseConfirm, cancellationToken).Contains(HomeScreen.Key("終了する"), StringComparison.Ordinal);
                if (running && isGame)
                {
                    Press(SwitchButton.B, 1000, "終わらせずに戻る", cancellationToken);
                    Press(SwitchButton.A, 3000, $"{users.Game}に戻る", cancellationToken);
                }
                else
                {
                    if (running)
                    {
                        if (!HomeText(HomeScreen.SoftwareName, cancellationToken).Contains("HOME", StringComparison.Ordinal))
                        {
                            Press(SwitchButton.B, 1000, "終わらせずに閉じる", cancellationToken);
                            WaitHome(HomeScreen.SoftwareName, ConsoleUserSettings.HomeSoftware, 3, "ポケモン HOME", cancellationToken);
                            Press(SwitchButton.X, 1500, "HOME を終わる", cancellationToken);
                            WaitHome(HomeScreen.CloseConfirm, "終了する", 6, "ソフトを終わる確認", cancellationToken);
                        }

                        Press(SwitchButton.A, 5000, "HOME を終わる", cancellationToken);
                    }

                    StartSoftware(users.Game, users.UserOf(users.Game), null, cancellationToken).Dispose();
                }

                if (!StartFromTitle(cancellationToken))
                {
                    throw new HatchStopException($"{users.Game}に戻れませんでした。ゲームの画面を確かめてください。");
                }

                Sleep(2000, cancellationToken);
            }

            s_outOfGame = false;
        }

        /// <summary>
        /// タイトル画面からフィールドに出るまで進める。「PRESS A BUTTON」が出てすぐの A は受け付けられないことがあるので、
        /// 文字が出ている間だけ、A を押し直す（フィールドに出た後に余分な A を押さないため）。
        /// </summary>
        private bool StartFromTitle(CancellationToken cancellationToken)
        {
            Sleep(2000, cancellationToken);
            for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 180;)
            {
                if (HomeText(HomeScreen.GameTitle, cancellationToken).Contains("PRESS", StringComparison.Ordinal))
                {
                    Press(SwitchButton.A, 4000, "ゲームを始める", cancellationToken);
                }
                else if (WaitBrightField(1000, cancellationToken))
                {
                    return true;
                }
            }

            return false;
        }

        // ------------------------------------------------------------------
        // 本体のホーム画面
        // ------------------------------------------------------------------

        private void QuitSoftware(string software, CancellationToken cancellationToken)
        {
            Press(SwitchButton.Home, 2000, "本体のホーム画面を開く", cancellationToken);
            WaitHome(HomeScreen.SoftwareName, software, 10, "本体のホーム画面", cancellationToken);
            Press(SwitchButton.X, 1500, $"{software}を終わる", cancellationToken);
            WaitHome(HomeScreen.CloseConfirm, "終了する", 6, "ソフトを終わる確認", cancellationToken);
            Press(SwitchButton.A, 5000, "「終了する」を選ぶ", cancellationToken);
        }

        /// <summary>ソフトを選び、ユーザーを選んで起動する。otherUser を渡すと、そのユーザーのアイコンを返す（渡さなければ空）。</summary>
        private Mat StartSoftware(string software, string user, string? otherUser, CancellationToken cancellationToken)
        {
            for (int i = 0; ; i++)
            {
                if (HomeText(HomeScreen.SoftwareName, cancellationToken).Contains(HomeScreen.Key(software), StringComparison.Ordinal))
                {
                    break;
                }

                if (i >= 11)
                {
                    throw new HatchStepException($"本体のホーム画面に「{software}」が見つかりません。");
                }

                Press(SwitchButton.DpadRight, 700, "次のソフトへ", cancellationToken);
            }

            Press(SwitchButton.A, 2500, $"{software}を起動する", cancellationToken);
            WaitHome(HomeScreen.WhoPlays, "ソフト", 15, "ユーザーを選ぶ画面", cancellationToken);
            int target = FindUser(user, cancellationToken);
            var otherIcon = new Mat();
            if (otherUser is not null)
            {
                int other = FindUser(otherUser, cancellationToken);
                using Mat frame = CaptureBase(cancellationToken);
                otherIcon = HomeScreen.UserIcon(frame, other);
                for (int index = 0; index < HomeScreen.UserCount; index++)
                {
                    using Mat icon = HomeScreen.UserIcon(frame, index);
                    if (index != other && HomeScreen.IsSameIcon(icon, otherIcon))
                    {
                        throw new HatchStepException("ゲームのユーザーと同じアイコンのユーザーがいるので、HOME でつなぐ人を決められませんでした。");
                    }
                }
            }

            for (int i = 0; ; i++)
            {
                int selected = SelectedUser(cancellationToken);
                if (selected == target)
                {
                    break;
                }

                if (selected < 0 || i >= HomeScreen.UserCount * 2)
                {
                    throw new HatchStepException("ユーザーを選ぶ画面で、どのユーザーが選ばれているか分かりませんでした。");
                }

                Press(selected < target ? SwitchButton.DpadRight : SwitchButton.DpadLeft, 500, "ユーザーを選ぶ", cancellationToken);
            }

            Press(SwitchButton.A, 3000, "このユーザーで始める", cancellationToken);
            return otherIcon;
        }

        private int SelectedUser(CancellationToken cancellationToken)
        {
            // 選ばれている印は明るさが変わるので、分からなければ少し待って読み直す。
            for (int i = 0; i < 8; i++)
            {
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    int selected = HomeScreen.SelectedUser(frame);
                    if (selected >= 0)
                    {
                        return selected;
                    }
                }

                Sleep(300, cancellationToken);
            }

            return -1;
        }

        /// <summary>設定のユーザー（何番目か、名前）が、画面で左から何番目か。ログにはユーザー名を出さない。</summary>
        private int FindUser(string user, CancellationToken cancellationToken)
        {
            if (ConsoleUserSettings.PositionOf(user) is { } position)
            {
                return position < HomeScreen.UserCount ? position : throw new HatchStepException("決めてあるユーザーの番号が、画面の人数より多いです。");
            }

            List<int> matches = Enumerable.Range(0, HomeScreen.UserCount)
                .Where(index => IsSameUser(HomeWords(HomeScreen.UserName(index), cancellationToken), HomeScreen.Words(user)))
                .ToList();
            return matches.Count == 1
                ? matches[0]
                : throw new HatchStepException("決めてあるユーザーの名前が、画面で 1 人に決められませんでした。「/ユーザー」で、左から何番目かを決めてください。");
        }

        /// <summary>名前が同じか。同じ文字が 2 回読まれてつながることがあるので、1 語ずつ比べる。</summary>
        private static bool IsSameUser(string[] shown, string[] wanted) =>
            shown.Any(a => wanted.Any(b => HomeScreen.Distance(a, b) <= Math.Max(a.Length, b.Length) / 4));

        // ------------------------------------------------------------------
        // ポケモン HOME
        // ------------------------------------------------------------------

        private void OpenHomeBoxes(string game, Mat linkedIcon, CancellationToken cancellationToken)
        {
            WaitHome(HomeScreen.PushButton, "PUSH", 90, "HOME のタイトル", cancellationToken);
            Press(SwitchButton.A, 3000, "HOME を始める", cancellationToken);
            WaitHome(HomeScreen.MainMenu, "メインメニュー", 150, "HOME のメインメニュー", cancellationToken);
            Sleep(1000, cancellationToken);
            Press(SwitchButton.A, 3000, "「ポケモン」を選ぶ", cancellationToken);
            WaitHome(HomeScreen.ChooseGame, "連動する", 40, "つなぐゲームを選ぶ画面", cancellationToken);
            Sleep(1000, cancellationToken);
            if (!IsLinkedUser(linkedIcon, cancellationToken))
            {
                ChooseLinkedUser(linkedIcon, cancellationToken);
            }

            for (int i = 0; ; i++)
            {
                if (HomeText(HomeScreen.ChosenGame, cancellationToken).Contains(HomeScreen.Key(game), StringComparison.Ordinal))
                {
                    break;
                }

                if (i >= 8)
                {
                    throw new HatchStepException($"HOME で、つなぐゲームの「{game}」が見つかりません。");
                }

                Press(SwitchButton.DpadRight, 700, "次のゲームへ", cancellationToken);
            }

            Press(SwitchButton.A, 1500, $"{game}とつなぐ", cancellationToken);
            WaitHome(HomeScreen.Message, "連動", 15, "ゲームとつなぐ確認", cancellationToken);
            PressBand("ハイ", 3000, cancellationToken);
            WaitBoxes(60, cancellationToken);
        }

        private bool IsLinkedUser(Mat linkedIcon, CancellationToken cancellationToken)
        {
            using Mat frame = CaptureBase(cancellationToken);
            using Mat icon = HomeScreen.LinkedIcon(frame);
            return HomeScreen.IsSameIcon(icon, linkedIcon);
        }

        /// <summary>
        /// つなぐゲームのユーザーを、linkedIcon の人に変える。
        /// 名前は英字と数字の読みちがいが多いので、本体のユーザー選びで見たアイコンと比べる。
        /// </summary>
        private void ChooseLinkedUser(Mat linkedIcon, CancellationToken cancellationToken)
        {
            _log("HOME でつなぐゲームのユーザーが違うので、選び直します。");
            Press(SwitchButton.DpadUp, 800, "ユーザーの欄へ", cancellationToken);
            Press(SwitchButton.A, 1500, "ユーザーを変える", cancellationToken);
            PressBand("ハイ", 2000, cancellationToken);
            for (int i = 0; ; i++)
            {
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    if (HomeScreen.FindBand(frame) is { } band)
                    {
                        using Mat icon = HomeScreen.ListIcon(frame, band);
                        if (HomeScreen.IsSameIcon(icon, linkedIcon))
                        {
                            break;
                        }
                    }
                }

                if (i >= 10)
                {
                    throw new HatchStepException("HOME のユーザーの一覧に、ゲームのユーザーが見つかりません。");
                }

                Press(SwitchButton.DpadDown, 500, "次のユーザーへ", cancellationToken);
            }

            Press(SwitchButton.A, 3000, "このユーザーにする", cancellationToken);
            WaitHome(HomeScreen.ChooseGame, "連動する", 20, "つなぐゲームを選ぶ画面", cancellationToken);
            Sleep(1000, cancellationToken);
            if (!IsLinkedUser(linkedIcon, cancellationToken))
            {
                throw new HatchStepException("HOME でつなぐゲームのユーザーを変えられませんでした。");
            }

            Press(SwitchButton.DpadDown, 800, "ゲームの欄へ", cancellationToken);
        }

        /// <summary>しぼりこみで名前を選び、使う 1 匹にカーソルを合わせる。いなければ、ボックスの画面に戻って false。</summary>
        private bool SelectInHome(ParentTarget parent, IReadOnlySet<int> refused, CancellationToken cancellationToken, out int index, out string? ball)
        {
            index = -1;
            ball = null;
            Press(SwitchButton.X, 3500, "「いちらん」を開く", cancellationToken);
            WaitHome(HomeScreen.ListTitle, "一覧", 15, "ポケモン一覧", cancellationToken);
            Press(SwitchButton.X, 2000, "「しぼりこみ」を開く", cancellationToken);
            WaitHome(HomeScreen.FilterTitle, "シホリ", 10, "しぼりこみ条件", cancellationToken);
            if (!BandText(cancellationToken).Contains(HomeScreen.Key("ポケモン"), StringComparison.Ordinal))
            {
                throw new HatchStepException("しぼりこみ条件の「ポケモン」が選ばれていません。");
            }

            Press(SwitchButton.A, 1500, "ポケモンで探す", cancellationToken);
            int initial = HomeScreen.InitialIndex(parent.Name);
            for (int i = 0; i < initial; i++)
            {
                Press(SwitchButton.DpadDown, ListPressWait, $"頭の文字「{parent.Name[0]}」へ", cancellationToken, confirm: false);
            }

            Sleep(500, cancellationToken);
            _log($"頭の文字の欄: {BandText(cancellationToken)}（{parent.Name} を探す）");
            Press(SwitchButton.A, 1500, "頭の文字を決める", cancellationToken);
            bool listed = FindInNameList(parent.Name, cancellationToken);
            bool exists = false;
            if (listed)
            {
                Sleep(1500, cancellationToken);
                exists = !HomeText(HomeScreen.NoMatch, cancellationToken).Contains(HomeScreen.Key("条件"), StringComparison.Ordinal);
            }

            if (!exists)
            {
                _log($"HOME に「{parent.Name}」はいませんでした。");
                BackToBoxes(cancellationToken);
                return false;
            }

            Press(SwitchButton.A, 1500, $"「{parent.Name}」でしぼりこむ", cancellationToken);
            Press(SwitchButton.B, 2000, "一覧に戻る", cancellationToken);
            WaitHome(HomeScreen.ListTitle, "一覧", 10, "ポケモン一覧", cancellationToken);
            string count = HomeText(HomeScreen.ListCount, cancellationToken, keepSlash: true);
            Match match = Regex.Match(count, @"(\d+)\s*[/／]\s*(\d+)");
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out int shown) || !int.TryParse(match.Groups[2].Value, out int all) || shown >= all)
            {
                throw new HatchStepException($"しぼりこんだ数を読めませんでした（{count}）。");
            }

            if (shown == 0)
            {
                _log($"HOME に「{parent.Name}」はいませんでした。");
                BackToBoxes(cancellationToken);
                return false;
            }

            _log($"HOME の一覧で「{parent.Name}」が {shown} 匹見つかりました。");
            for (int i = 0; i < Math.Min(shown, MaxCandidates); i++)
            {
                if (i > 0)
                {
                    Press(SwitchButton.DpadRight, 500, "次のポケモンへ", cancellationToken, confirm: false);
                }

                using Mat frame = CaptureBase(cancellationToken);
                string where = HomeScreen.Key(ReadText(frame, HomeScreen.WhereIs));
                string? read = BallIcons.ReadInHome(frame, out double difference);
                bool inHome = where.Contains("HOME", StringComparison.Ordinal);
                string? blocked = HomeScreen.BlockedMark(frame, i);
                _log($"  {i + 1} 匹目: {(inHome ? "HOME" : "HOME ではない所")}、ボール {read ?? "見分けられません"}（差 {difference:F1}）{(blocked is null ? "" : $"、{blocked}ので使いません")}");
                if (blocked is not null)
                {
                    _blockedInHome.Add(blocked);
                    continue;
                }

                if (inHome && !refused.Contains(i) && (parent.Ball.Length == 0 || read == parent.Ball))
                {
                    index = i;
                    ball = read;
                    return true;
                }
            }

            _log($"HOME に、使える「{parent.Describe}」はいませんでした。");
            BackToBoxes(cancellationToken);
            return false;
        }

        /// <summary>名前の一覧で、name の行にカーソルを合わせる。一覧に無ければ false。</summary>
        private bool FindInNameList(string name, CancellationToken cancellationToken)
        {
            string wanted = HomeScreen.Key(name);
            var rows = new List<string>();
            var words = new List<string>();
            bool wentAround = false;
            for (int i = 0; i < MaxListRows; i++)
            {
                string[] read = SettledBandWords(cancellationToken);
                if (read.Contains(wanted))
                {
                    return true;
                }

                // 一番下の次は、一番上に戻る。下で止まる時は、同じ行が続く。
                string text = read.LastOrDefault() ?? string.Empty;
                if (rows.Count > 1 && text.Length > 0 && (text == rows[0] || (text == rows[^1] && text == rows[^2])))
                {
                    wentAround = true;
                    break;
                }

                rows.Add(text);
                words.AddRange(read);
                Press(SwitchButton.DpadDown, ListPressWait, "次の名前へ", cancellationToken, confirm: false);
            }

            // 1 文字だけ読みちがえた言葉が 1 つだけあれば、それを使う。ほかのポケモンの名前と同じなら使わない。
            List<string> near = words.Where(word => wanted.Length >= 4 && HomeScreen.Distance(word, wanted) == 1).Distinct().ToList();
            bool isOtherPokemon = near.Count == 1 && PokemonData.PokemonDatabase.All.Any(entry => entry.Name != name && HomeScreen.Key(entry.Name) == near[0]);
            _log($"名前の一覧 {rows.Count} 行に「{name}」と同じ行はありません。似た行: {(near.Count == 0 ? "なし" : string.Join("、", near))}");
            if (near.Count != 1 || isOtherPokemon)
            {
                if (!wentAround || rows.Count(row => row.Length == 0) > rows.Count / 5)
                {
                    // 読めていない行が多いのに「いない」と決めると、まちがった知らせになる。
                    throw new HatchStepException($"HOME の名前の一覧を読み切れなかったので、「{name}」がいるか分かりませんでした。何も動かさずに止めました。");
                }

                return false;
            }

            for (int i = 0; i < MaxListRows; i++)
            {
                if (SettledBandWords(cancellationToken).Contains(near[0]))
                {
                    return true;
                }

                Press(SwitchButton.DpadDown, ListPressWait, "似た名前へ戻る", cancellationToken, confirm: false);
            }

            return false;
        }

        /// <summary>一覧で選んでいる子を、ゲーム側の空いているマスへ移す。ゲームに引き出せない子なら、持つのをやめて false。</summary>
        private bool MoveToGame(ParentTarget parent, string? ball, CancellationToken cancellationToken)
        {
            Press(SwitchButton.A, 1000, "メニューを開く", cancellationToken);
            PressBand("ボックスへ", 3500, cancellationToken);
            WaitBoxes(15, cancellationToken);
            for (int i = 0; ; i++)
            {
                using (Mat frame = CaptureBase(cancellationToken))
                {
                    if (HomeScreen.IsSingleMode(frame))
                    {
                        break;
                    }
                }

                if (i >= 3)
                {
                    throw new HatchStepException("1 匹ずつ動かすカーソル（赤）に変えられませんでした。");
                }

                Press(SwitchButton.ZL, 900, "1 匹ずつ動かすカーソルにする", cancellationToken);
            }

            Press(SwitchButton.A, 1000, "メニューを開く", cancellationToken);
            PressBand("いどうする", 1200, cancellationToken);
            WaitHome(HomeScreen.BackHint, "やめる", 6, "持っている印", cancellationToken);
            for (int i = 0; !IsOnGameSide(cancellationToken); i++)
            {
                if (i >= 7)
                {
                    throw new HatchStepException("ゲーム側のボックスへ動かせませんでした。");
                }

                Press(SwitchButton.DpadRight, 400, "ゲーム側のボックスへ", cancellationToken);
            }

            int cursorRow = FindHoldingRow(cancellationToken);
            for (int page = 0; page < BoxCount; page++)
            {
                if (TryDropInEmptyCell(parent, ball, cursorRow, cancellationToken) is { } accepted)
                {
                    return accepted;
                }

                Press(SwitchButton.R, 1200, "ゲームの次のボックスへ", cancellationToken);
            }

            throw new HatchStepException("ゲームのボックスに、空いているマスが見つかりません。");
        }

        /// <summary>今のゲーム側のボックスの空いているマスに置く。空きが無ければ null、ゲームに引き出せない子なら false。カーソルは左から 2 列目（1）の cursorRow の段にある。</summary>
        private bool? TryDropInEmptyCell(ParentTarget parent, string? ball, int cursorRow, CancellationToken cancellationToken)
        {
            // 持っている手の絵と名前の札が、カーソルの段と 1 つ上の段に重なるので、そこは数えない。
            (int Row, int Column)? empty = null;
            int boxIndex;
            using (Mat frame = CaptureBase(cancellationToken))
            {
                for (int row = 0; row < HomeScreen.BoxRows && empty is null; row++)
                {
                    if (row == cursorRow || row == cursorRow - 1)
                    {
                        continue;
                    }

                    for (int column = 0; column < HomeScreen.BoxColumns; column++)
                    {
                        if (HomeScreen.GameCellDeviation(frame, row, column) < 8)
                        {
                            empty = (row, column);
                            break;
                        }
                    }
                }

                Match number = Regex.Match(ReadText(frame, HomeScreen.RightBoxNumber).Replace(" ", ""), @"^(\d+)[/／]");
                boxIndex = number.Success && int.TryParse(number.Groups[1].Value, out int value) && value >= 1 && value <= BoxCount ? value - 1 : -1;
            }

            if (empty is not { } cell)
            {
                return null;
            }

            for (int row = cursorRow; row != cell.Row; row += Math.Sign(cell.Row - cursorRow))
            {
                Press(cell.Row > cursorRow ? SwitchButton.DpadDown : SwitchButton.DpadUp, 400, "空いているマスの段へ", cancellationToken);
            }

            for (int column = 1; column != cell.Column; column += Math.Sign(cell.Column - 1))
            {
                Press(cell.Column > 1 ? SwitchButton.DpadRight : SwitchButton.DpadLeft, 400, "空いているマスへ", cancellationToken);
            }

            Sleep(500, cancellationToken);
            using (Mat frame = CaptureBase(cancellationToken))
            {
                if (HomeScreen.GameCellDeviation(frame, cell.Row, cell.Column) < 12)
                {
                    throw new HatchStepException("空いているマスにカーソルを合わせられませんでした。何も保存せずに止めました。");
                }
            }

            Press(SwitchButton.A, 1500, "空いているマスに置く", cancellationToken);
            if (!WaitDropped(cancellationToken))
            {
                _log($"「{parent.Name}」は、このゲームに引き出せないポケモンでした。元の場所に戻します。");
                Press(SwitchButton.A, 1500, "文を閉じる", cancellationToken);
                if (HomeText(HomeScreen.BackHint, cancellationToken).Contains(HomeScreen.Key("やめる"), StringComparison.Ordinal))
                {
                    Press(SwitchButton.B, 2000, "持つのをやめる", cancellationToken);
                }

                WaitHome(HomeScreen.BackHint, "わる", 6, "持つのをやめた印", cancellationToken);
                return false;
            }

            _homeArrival = (parent.Name, boxIndex, BoxPosition.Cell(cell.Row, cell.Column), ball);
            _log($"{(boxIndex < 0 ? "ゲームのボックス" : BoxName(boxIndex))}の{cell.Row + 1}段目{cell.Column + 1}列目に置きました。");
            if (boxIndex >= 0)
            {
                // 起動し直した後に、まずこのボックスを探す。
                parent.Selection.BoxIndex = boxIndex;
                parent.Selection.BoxName = BoxName(boxIndex);
            }

            return true;
        }

        /// <summary>置けたら true、「この ソフトでは 引き出せない ポケモンです！」と出たら false。</summary>
        private bool WaitDropped(CancellationToken cancellationToken)
        {
            for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 6; Sleep(300, cancellationToken))
            {
                if (HomeText(HomeScreen.BackHint, cancellationToken).Contains(HomeScreen.Key("わる"), StringComparison.Ordinal))
                {
                    return true;
                }

                if (HomeText(HomeScreen.Message, cancellationToken).Contains(HomeScreen.Key("せない"), StringComparison.Ordinal))
                {
                    return false;
                }
            }

            throw new HatchStepException("空いているマスに置けたか確かめられませんでした。何も保存せずに止めました。");
        }

        /// <summary>
        /// ゲーム側の一番左の列から 1 つ右へ動かして、持っている子のカーソルの段を見分ける。
        /// 手の絵と名前の札は、カーソルの段と、その上だけに重なるので、左の列で変わったマスのうち一番下がカーソルの段。
        /// </summary>
        private int FindHoldingRow(CancellationToken cancellationToken)
        {
            using Mat before = CaptureBase(cancellationToken);
            Press(SwitchButton.DpadRight, 800, "カーソルの段を見分ける", cancellationToken);
            using Mat after = CaptureBase(cancellationToken);
            int row = HomeScreen.LowestChangedRow(before, after);
            return row >= 0 ? row : throw new HatchStepException("持っている子のカーソルの場所が分かりませんでした。何も保存せずに止めました。");
        }

        private bool IsOnGameSide(CancellationToken cancellationToken)
        {
            using Mat frame = CaptureBase(cancellationToken);
            return HomeScreen.IsOnGameSide(frame);
        }

        private void BackToBoxes(CancellationToken cancellationToken)
        {
            for (int i = 0; i < 5; i++)
            {
                if (IsBoxes(cancellationToken))
                {
                    return;
                }

                Press(SwitchButton.B, 1500, "ボックスの画面に戻る", cancellationToken);
            }

            WaitBoxes(10, cancellationToken);
        }

        private void LeaveHome(bool save, CancellationToken cancellationToken)
        {
            Press(SwitchButton.Plus, 1500, "HOME を終わる", cancellationToken);
            string choice = BandText(cancellationToken);
            if (!choice.Contains(HomeScreen.Key("記録して"), StringComparison.Ordinal))
            {
                throw new HatchStepException($"HOME を終わるメニューが出ませんでした（{choice}）。");
            }

            if (save)
            {
                Press(SwitchButton.A, 3000, "「記録して終わる」を選ぶ", cancellationToken);
                WaitHome(HomeScreen.Message, "記録した", 180, "HOME の記録の終わり", cancellationToken);
                _log("HOME のレポートに記録しました。");
                Press(SwitchButton.A, 2000, "文を閉じる", cancellationToken);
            }
            else
            {
                Press(SwitchButton.DpadDown, 600, "「記録しないで終わる」へ", cancellationToken);
                PressBand("記録しないで", 1500, cancellationToken);
                PressBand("はい", 3000, cancellationToken);
            }

            WaitHome(HomeScreen.MainMenu, "メインメニュー", 120, "HOME のメインメニュー", cancellationToken);
            Sleep(1500, cancellationToken);
        }

        // ------------------------------------------------------------------
        // 画面を読む
        // ------------------------------------------------------------------

        /// <summary>選ばれている行の文字が word を含むのを確かめてから A を押す。「にがす」などをまちがえて選ばないため。</summary>
        private void PressBand(string word, int waitAfter, CancellationToken cancellationToken)
        {
            string wanted = HomeScreen.Key(word);
            string text = string.Empty;
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 5000; Sleep(300, cancellationToken))
            {
                text = BandText(cancellationToken);
                if (text.Contains(wanted, StringComparison.Ordinal))
                {
                    Press(SwitchButton.A, waitAfter, $"「{word}」を選ぶ", cancellationToken);
                    return;
                }
            }

            throw new HatchStepException($"「{word}」が選ばれているのを確かめられませんでした（読めた文字: {(text.Length == 0 ? "なし" : text)}）。");
        }

        private string BandText(CancellationToken cancellationToken)
        {
            using Mat frame = CaptureBase(cancellationToken);
            return HomeScreen.FindBand(frame) is { } band ? HomeScreen.Key(ReadText(frame, band)) : string.Empty;
        }

        /// <summary>選ばれている行の言葉。同じ行が 2 回以上読まれてつながることがあるので、空白で分けた物と、全部つなげた物を返す。</summary>
        private string[] BandWords(CancellationToken cancellationToken)
        {
            using Mat frame = CaptureBase(cancellationToken);
            return HomeScreen.FindBand(frame) is { } band ? HomeScreen.Words(ReadText(frame, band)) : Array.Empty<string>();
        }

        /// <summary>
        /// カーソルの動きが止まってから、選ばれている行の言葉を読む。動いている間は帯が薄くなって読めないので、
        /// 続けて 2 回同じに読めるまで待つ。時間内に読めなければ空。
        /// </summary>
        private string[] SettledBandWords(CancellationToken cancellationToken)
        {
            string[] last = Array.Empty<string>();
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 2000; Sleep(80, cancellationToken))
            {
                string[] read = BandWords(cancellationToken);
                if (read.Length > 0 && read.SequenceEqual(last))
                {
                    return read;
                }

                last = read;
            }

            return Array.Empty<string>();
        }

        private string[] HomeWords(Rect area, CancellationToken cancellationToken)
        {
            using Mat frame = CaptureBase(cancellationToken);
            return HomeScreen.Words(ReadText(frame, area));
        }

        private string HomeText(Rect area, CancellationToken cancellationToken, bool keepSlash = false)
        {
            using Mat frame = CaptureBase(cancellationToken);
            string text = ReadText(frame, area);
            return keepSlash ? text.Normalize(System.Text.NormalizationForm.FormKC) : HomeScreen.Key(text);
        }

        /// <summary>area に word が出るまで待つ。ユーザー名が写る画面もあるので、読めた文字はログに出さない。</summary>
        private void WaitHome(Rect area, string word, int seconds, string screen, CancellationToken cancellationToken)
        {
            string wanted = HomeScreen.Key(word);
            for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < seconds; Sleep(400, cancellationToken))
            {
                if (HomeText(area, cancellationToken).Contains(wanted, StringComparison.Ordinal))
                {
                    return;
                }
            }

            throw new HatchStepException($"{screen}が出ませんでした。");
        }

        private bool IsBoxes(CancellationToken cancellationToken) =>
            Regex.IsMatch(HomeText(HomeScreen.LeftBoxNumber, cancellationToken, keepSlash: true).Replace(" ", ""), @"\d+[/／]\d+");

        private void WaitBoxes(int seconds, CancellationToken cancellationToken)
        {
            for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < seconds; Sleep(400, cancellationToken))
            {
                if (IsBoxes(cancellationToken))
                {
                    Sleep(1000, cancellationToken);
                    return;
                }
            }

            throw new HatchStepException("HOME のボックスの画面が出ませんでした。");
        }

        /// <summary>HOME から持ってきて置いた子なら、ゲームの画面のボールのアイコンを見本として覚える。</summary>
        private void LearnBallOfArrival(BoxPosition cell, CancellationToken cancellationToken)
        {
            if (_homeArrival is not { Ball: { } ball } arrival || arrival.Box != _currentBoxIndex || arrival.Cell != cell)
            {
                return;
            }

            _homeArrival = null;
            if (BallIcons.CanReadInGame(ball))
            {
                return;
            }

            // 読みこみ中の灰色の仮のマークを覚えないように、少し待つ。
            Sleep(1500, cancellationToken);
            using Mat frame = CaptureBase(cancellationToken);
            BallIcons.LearnInGame(frame, ball);
            _log($"ゲームの画面の{ball}のアイコンを覚えました。");
        }
    }
}
