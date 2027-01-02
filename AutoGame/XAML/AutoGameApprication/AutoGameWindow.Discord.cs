using System.Text;
using AutoGameApprication.Automation;
using AutoGameApprication.EggHatching;
using AutoGameApprication.PokemonData;

namespace AutoGameApprication
{
    // Discord からの「状態」「停止」「次のポケモン」。どれも画面のスレッドで呼ぶ（TakeNextTarget だけは工程のスレッドから呼ばれる）。
    public partial class AutoGameWindow
    {
        /// <summary>止まっている時に、次のポケモンの指示が来たらすぐ始められるか。</summary>
        private enum ReadyForNext
        {
            /// <summary>始めない（予約だけする）。自分で止めた時・エラーで止まった時・ほかの操作をした後。</summary>
            No,

            /// <summary>タマゴは残っていないので、町へ移動するところから始める。</summary>
            FromTown,

            /// <summary>色違いが手持ちにいて、タマゴも残っている。色違いを残し、残りのタマゴをかえしてから切りかえる。</summary>
            FromRemainingEggs
        }

        private ReadyForNext _readyForNext = ReadyForNext.No;

        /// <summary>予約された次のポケモン。アプリを閉じると消える。</summary>
        private volatile NextHatchTarget? _next;

        public string DescribeForDiscord()
        {
            var text = new StringBuilder();
            if (IsRunning)
            {
                EggHatchSettings egg = EggSettings;
                string hatch = string.IsNullOrWhiteSpace(egg.Hatch.PokemonName) ? "（名前は未設定）" : egg.Hatch.PokemonName;
                text.AppendLine($"🥚 **自動孵化が動いています**: {hatch}{NextHatchTarget.DescribePower(egg.Steps.UseEggPower)}");
                text.AppendLine($"工程: {HatchStepRunner.DisplayName(_currentStep)}");
                if (_currentStep == GameState.WaitEggGeneration && _runner?.NoPowerProgress is { } eggs)
                {
                    text.AppendLine($"集めたタマゴ: {eggs}");
                }

                text.AppendLine($"孵した数: {_runner?.HatchedTotal ?? 0} 匹");
                if (_runner is { ShinyKept: > 0 } runner)
                {
                    text.AppendLine($"残した色違い候補: {string.Join("、", runner.KeptShinyPlaces)}");
                }
            }
            else if (FieldPanel.IsRunning)
            {
                text.AppendLine("🔎 **フィールドの色違い探しが動いています**");
            }
            else
            {
                text.AppendLine("💤 **今は動いていません**");
                if (!string.IsNullOrWhiteSpace(MessageText.Text))
                {
                    text.AppendLine($"最後の様子: {MessageText.Text}");
                }
            }

            if (_switch is { } change)
            {
                text.AppendLine($"切りかえ待ち: {(change.Field ? "今あるタマゴを全部かえして逃がしてから" : "切りのいい所で止めて")}、{change.Describe}を始めます");
            }

            text.Append(_next is { } next ? $"次の予約: {next.Describe}" : "次の予約: なし");
            return text.ToString();
        }

        public string StopFromDiscord()
        {
            if (!IsRunning && !FieldPanel.IsRunning)
            {
                return "今は動いていません。";
            }

            string what = IsRunning ? "自動孵化" : "フィールドの色違い探し";
            StopAutomation();
            return $"🛑 {what}を止めています。" + (_next is null ? "" : "\n次のポケモンの予約は残しています（消すには「/次 取り消し」）。");
        }

        /// <param name="controllerBusy">ほかの画面がコントローラーを自動で動かしているか。</param>
        public string SetNextFromDiscord(string pokemon, string? parent, string? ball, string? power, bool controllerBusy)
        {
            if (pokemon.Trim() is "取り消し" or "取消" or "なし")
            {
                bool had = _next is not null;
                _next = null;
                return had ? "次のポケモンの予約を消しました。" : "予約はありません。";
            }

            GameSettings settings = _mainWindow.Settings;
            NextHatchTarget? target = NextHatchTarget.Create(pokemon, parent, ball, power, PokemonDatabase.ForGame(settings.GameTitleId), settings.GameTitle, out string error);
            if (target is null)
            {
                return $"❌ {error}";
            }

            _next = target;
            AppLog.Write($"Discord から、次に孵化させるポケモンが予約されました: {target.Describe}");
            string repeat = RepeatUntilShinyCheckBox.IsChecked == true
                ? ""
                : "\n⚠️「タマゴが無くなったら最初からやり直す」がオフなので、色違いが出る前にタマゴが無くなると、そこで終わります。";
            if (IsRunning)
            {
                return $"✅ 予約しました: **{target.Describe}**\n色違いが出たら、残りのタマゴをかえしてから切りかえます。{repeat}";
            }

            ReadyForNext ready = _readyForNext;
            if (ready == ReadyForNext.No || FieldPanel.IsRunning || controllerBusy)
            {
                return $"✅ 予約しました: **{target.Describe}**\n" +
                       (FieldPanel.IsRunning || controllerBusy ? "今はほかの操作が動いているので" : "自動孵化は動いていないので") +
                       $"、まだ始めません。すぐに始めるなら「/開始 予約」を送ってください。{repeat}";
            }

            ShowMode(field: false);
            if (ready == ReadyForNext.FromTown)
            {
                // タマゴは残っていないので、すぐに切りかえて始める。
                _next = null;
                ApplyTarget(target);
                StartRun(GameState.FlyToTown, fromDiscord: true, writeReport: true);
            }
            else
            {
                StartRun(GameState.CheckShiny, fromDiscord: true);
            }

            if (!IsRunning)
            {
                // つなぎ直しなどで始められなかった時は、直してからもう一度指示できるように戻す。
                _readyForNext = ready;
                return $"⚠️ **{target.Describe}** に決めましたが、始められませんでした: {MessageText.Text}";
            }

            return ready == ReadyForNext.FromTown
                ? $"▶️ **{target.Describe}** の孵化を始めます。先にゲームのレポートを書きます（書けなければ、止まって知らせます）。{repeat}"
                : $"▶️ 始めました。残りのタマゴをかえしてから、**{target.Describe}** に切りかえます。{repeat}";
        }

        /// <summary>ポケモンの指定を孵化の設定に書きこみ、画面の表示も合わせる。画面のスレッドで呼ぶ。</summary>
        private void ApplyTarget(NextHatchTarget target)
        {
            ApplyToSettings();
            target.ApplyTo(EggSettings);
            LoadFromSettings();
        }

        /// <summary>工程のスレッドから呼ばれる。予約があれば設定に書きこんで知らせ、説明を返す。</summary>
        private string? TakeNextTarget() => Dispatcher.Invoke(() =>
        {
            if (_next is not { } target)
            {
                return null;
            }

            _next = null;
            ApplyTarget(target);
            HatchStatusReporter.Write(new HatchStatus("warning", $"次は {target.Describe} を孵化します。", "switch",
                HatchStepRunner.DisplayName(GameState.FlyToTown), "", _runner?.HatchedTotal ?? 0, _runner?.Restarts ?? 0, null, DateTime.Now));
            return target.Describe;
        });
    }
}
