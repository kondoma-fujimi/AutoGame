using AutoGameApprication.Automation;
using AutoGameApprication.EggHatching;
using AutoGameApprication.FieldSearch;
using AutoGameApprication.PokemonData;

namespace AutoGameApprication
{
    // Discord の「/開始」。卵孵化とフィールドの色違い探しを、切りのいい所で止めてから切りかえる。
    // 色違い候補が出ている時や、エラーで止まったままの時は、画面を動かすと失うおそれがあるので切りかえない。
    public partial class AutoGameWindow
    {
        /// <summary>切りかえ先。</summary>
        private sealed record PendingSwitch(bool Field, NextHatchTarget? Target, bool? EggPower = null)
        {
            public string Describe => Field ? "フィールドの色違い探し" : Target is null ? $"自動孵化{NextHatchTarget.DescribePower(EggPower)}" : $"{Target.Describe} の孵化";
        }

        /// <summary>切りのいい所を待っている切りかえ。</summary>
        private volatile PendingSwitch? _switch;

        /// <summary>止まったまま、人が確かめるまで触らない方がよいわけ（色違い候補・エラー）。無ければ null。アプリで始めると消える。</summary>
        private string? _attention;

        /// <summary>
        /// 自動孵化がエラーで止まっただけで、色違いの候補は出ていないか。この時は、Discord の指示で始め直してよい
        /// （戦闘中なら、始める前の片付けで、逃げずに止まる）。
        /// </summary>
        private bool _canRestart;

        private bool MustNotTouch => _attention is not null && !_canRestart;

        /// <param name="controllerBusy">どこかがコントローラーを自動で動かしているか。</param>
        public string SwitchFromDiscord(bool field, string? pokemon, string? parent, string? ball, string? power, bool controllerBusy)
        {
            NextHatchTarget? target = null;
            if (!field && (!string.IsNullOrWhiteSpace(pokemon) || !string.IsNullOrWhiteSpace(parent) || !string.IsNullOrWhiteSpace(ball)))
            {
                GameSettings settings = _mainWindow.Settings;
                target = NextHatchTarget.Create(pokemon, parent, ball, power, PokemonDatabase.ForGame(settings.GameTitleId), settings.GameTitle, out string error);
                if (target is null)
                {
                    return $"❌ {(string.IsNullOrWhiteSpace(pokemon) ? "「ポケモン」も選んでください。" : error)}";
                }
            }

            bool? eggPower = field ? null : NextHatchTarget.ParsePower(power);
            var change = new PendingSwitch(field, target, eggPower);
            if (IsRunning && _runCancellation!.IsCancellationRequested)
            {
                return "今止めている途中です。少し待ってからもう一度送ってください。";
            }

            if (field ? FieldPanel.IsRunning : IsRunning)
            {
                // 頼んだ方がもう動いている。反対への切りかえを待っていたら、それをやめて続ける。
                bool waiting = CancelSwitch();
                if (!field && target is null && eggPower is { } changed)
                {
                    SetEggPower(changed);
                    return $"✅ {(waiting ? "切りかえをやめて、" : "")}次に町でタマゴを集める時から、**孵化パワー{(changed ? NextHatchTarget.PowerOn : NextHatchTarget.PowerOff)}** にします。今の孵化はそのまま続けます。";
                }

                return waiting ? "切りかえをやめて、今のまま続けます。"
                    : field ? "フィールドの色違い探しは、もう動いています。"
                    : target is null ? "自動孵化は、もう動いています。"
                    : "自動孵化は、もう動いています。ポケモンを変えるには「/次」を使ってください（色違いが出た後に切りかわります）。";
            }

            if (IsRunning || FieldPanel.IsRunning)
            {
                if (IsRunning ? _runner?.ShinyKept > 0 : FieldPanel.ShinySeen)
                {
                    return "✨ 色違いの候補が出ているので、今は切りかえられません。";
                }

                _switch = change;
                if (FieldPanel.IsRunning)
                {
                    FieldPanel.RequestStopAtBoundary();
                }

                AppLog.Write($"Discord から切りかえを頼まれました: {change.Describe}");
                return field
                    ? $"🔀 今あるタマゴを全部かえし、色違いでなければ逃がしてから、**{change.Describe}** を始めます。時間がかかるので、始まったら知らせます。"
                    : $"🔀 切りのいい所で止めて、**{change.Describe}** を始めます。始まったら知らせます。";
            }

            if (MustNotTouch)
            {
                return $"⚠️ 止まったままの画面を確かめるまで、今は切りかえられません。\n{_attention}" +
                       (_readyForNext != ReadyForNext.No ? "\n孵化を続けるなら「/次」を使えます。" : "");
            }

            if (controllerBusy)
            {
                return "アプリのほかの画面が Switch を操作しているので、今は始められません。";
            }

            return StartSwitch(change) is { } failure ? $"⚠️ 始められませんでした: {failure}" : $"▶️ **{change.Describe}** を始めます。先にゲームのレポートを書きます（書けなければ、止まって知らせます）。";
        }

        /// <summary>Discord の「/開始 予約」。止まっている時に、「/次」の予約をすぐに始める。</summary>
        public string StartReservedFromDiscord(bool controllerBusy)
        {
            if (_next is not { } target)
            {
                return "予約はありません。「/開始 孵化 ポケモン:…」で、ポケモンを選んで始められます。";
            }

            if (IsRunning || FieldPanel.IsRunning)
            {
                return "まだ動いています。すぐに変えるなら、「/停止」で止めてから、もう一度送ってください。";
            }

            if (MustNotTouch)
            {
                return $"⚠️ 止まったままの画面を確かめるまで、今は始められません。\n{_attention}";
            }

            if (controllerBusy)
            {
                return "アプリのほかの画面が Switch を操作しているので、今は始められません。";
            }

            _next = null;
            if (StartSwitch(new PendingSwitch(false, target)) is { } failure)
            {
                _next = target;
                return $"⚠️ 始められませんでした（予約は残しています）: {failure}";
            }

            return $"▶️ 予約していた **{target.Describe}** の孵化を始めます。先にゲームのレポートを書きます（書けなければ、止まって知らせます）。";
        }

        /// <summary>先にゲームのレポートを書いて、切りかえ先を始める。始められなければ、そのわけを返す。</summary>
        private string? StartSwitch(PendingSwitch change)
        {
            ShowMode(change.Field);
            if (change.Field)
            {
                return FieldPanel.TryStart(writeReport: true);
            }

            if (change.Target is { } target)
            {
                ApplyTarget(target);
            }
            else if (change.EggPower is { } eggPower)
            {
                SetEggPower(eggPower);
            }

            StartRun(GameState.FlyToTown, fromDiscord: true, writeReport: true);
            return IsRunning ? null : MessageText.Text;
        }

        /// <summary>食事をしてタマゴパワーをつけるかを変え、画面の表示も合わせる。</summary>
        private void SetEggPower(bool on)
        {
            (EggSettings.Steps ??= new HatchStepSettings()).UseEggPower = on;
            ShowRepeatUntilShiny();
        }

        /// <summary>待っている切りかえをやめる。待っていたら true。</summary>
        private bool CancelSwitch()
        {
            bool waiting = _switch is not null;
            _switch = null;
            FieldPanel.CancelStopRequest();
            return waiting;
        }

        /// <summary>孵化を切りのいい所で止めるか（工程のスレッドから呼ばれる）。色違いを残した後は、切りかえずに続ける。</summary>
        private bool IsPauseRequested(HatchStepRunner runner)
        {
            if (_switch is not { Field: true } change)
            {
                return false;
            }

            if (runner.ShinyKept == 0)
            {
                return true;
            }

            _switch = null;
            DiscordWebhookNotifier.Instance.NotifyReply($"✨ 色違いの候補が出たので、{change.Describe}への切りかえをやめて、孵化を続けます。");
            return false;
        }

        private void OnFieldSearchRunningChanged()
        {
            // 色違い探しを動かした後は、孵化が止まった時と場所も画面も違うので、「/次」ですぐには始めない。
            _readyForNext = ReadyForNext.No;
            if (FieldPanel.IsRunning)
            {
                _attention = null;
            }
        }

        private void OnFieldSearchFinished(FieldSearchEnd end, string message)
        {
            _canRestart = false;
            _attention = end is FieldSearchEnd.Shiny or FieldSearchEnd.Error ? message : null;
            ContinueSwitch(end == FieldSearchEnd.Finished, message);
        }

        private void OnHatchFinished(Exception? failure, string message) =>
            ContinueSwitch(failure is HatchPausedException || (failure is null && _attention is null), message);

        /// <summary>前の操作が終わった後に、待っていた切りかえを行う。切りのいい所で終わっていなければ、やめて知らせる。</summary>
        private void ContinueSwitch(bool clean, string message)
        {
            if (_switch is not { } change)
            {
                return;
            }

            _switch = null;
            string? failure = !clean ? message
                : IsRunning || FieldPanel.IsRunning ? "ほかの操作が動いています。"
                : StartSwitch(change);
            string result = failure is null
                ? $"▶️ **{change.Describe}** に切りかえます。先にゲームのレポートを書いてから始めます（書けなければ、止まって知らせます）。"
                : $"⚠️ **{change.Describe}** に切りかえられませんでした: {failure}";
            AppLog.Write(result);
            DiscordWebhookNotifier.Instance.NotifyReply($"{result}\n時刻: {DateTime.Now:yyyy-MM-dd HH:mm}");
        }
    }
}
