using AutoGameApprication.Automation;

namespace AutoGameApprication.EggHatching
{
    /// <summary>ほかの操作に切りかえるため、切りのいい所で止めたとき。フィールドに立っていて、手持ちにタマゴは無い。</summary>
    public sealed class HatchPausedException : HatchStopException
    {
        public HatchPausedException() : base("切りのいい所で止めました。")
        {
        }
    }

    // 切りかえを頼まれた時に、切りのいい所で止まる。
    // 集めたタマゴがあれば、新しいタマゴは作りに行かず、手持ちとボックスのタマゴを全部かえして、色違いでなければ逃がしてから止まる
    // （全部かえし終わった所の判定は、工程 RefillEgg にある）。
    public sealed partial class HatchStepRunner
    {
        /// <summary>切りのいい所で止まるよう頼まれているか。工程を実行するスレッドから呼ばれる。</summary>
        public Func<bool>? PauseRequested { get; set; }

        private bool IsPauseRequested => PauseRequested?.Invoke() == true;

        /// <summary>この工程の前なら、タマゴが無い時に止まれるか（ピクニック中と、タマゴをかえし始めた後は止まらない）。</summary>
        private static bool CanPauseBefore(GameState state) => state is
            GameState.FlyToTown or GameState.GatherParents or GameState.GetEggPower or GameState.StartPicnic or
            GameState.SetupParty;

        /// <summary>頼まれていて、かえすタマゴが無ければ HatchPausedException で止まる。タマゴがあれば止まらず、それをかえすための工程を返す。</summary>
        private GameState PauseOrContinue(GameState state, CancellationToken cancellationToken)
        {
            if (!CanPauseBefore(state) || !IsPauseRequested)
            {
                return state;
            }

            QuitPicnicIfOpen(cancellationToken);
            // 受け取ったタマゴは、手持ちが空いていれば手持ちに、いっぱいならボックスに入る。
            bool eggsInBox = state == GameState.SetupParty && _eggsThisPower > 0;
            if (!eggsInBox && CountEggsInParty(cancellationToken) == 0)
            {
                throw new HatchPausedException();
            }

            _log("切りかえを頼まれましたが、タマゴがあるので、全部かえして色違いを確かめてから止まります。");
            return GameState.SetupParty;
        }

        /// <summary>始める前に、ゲームのレポートを書く。切りかえで始める時に使う。</summary>
        public bool WriteReportFirst { get; set; }

        /// <summary>切りかえ先を始める前に、レポートを書く。書けたと確かめられなければ、始めずに止まる。</summary>
        public void WriteReportOrStop(CancellationToken cancellationToken)
        {
            ReturnToGameIfNeeded(cancellationToken);
            // ボックスなどが開いたままだと X の働きが変わるので、先に閉じる。戦闘中なら逃げずに止まる。
            StopIfInBattle(cancellationToken);
            CloseLeftoverScreen(cancellationToken);
            // メニューが開かないなど、1 回だけうまくいかないこともあるので、もう一度だけ書き直す。
            if (!WriteReport(cancellationToken) && !WriteReport(cancellationToken))
            {
                throw new HatchStopException("切りかえの前のレポートが書けたか確かめられないので、始めずに止めました。ゲームの画面を確かめて、レポートを書いてください。");
            }

            _log("切りかえの前に、レポートを書きました。");
        }

        /// <summary>離れた所の指示で始める前の画面の片付け。戦闘中なら、相手が色違いかもしれないので、逃げずに止まる。</summary>
        private void CloseScreensBeforeStart(CancellationToken cancellationToken)
        {
            ReturnToGameIfNeeded(cancellationToken);
            StopIfInBattle(cancellationToken);
            RecoverToField(cancellationToken);
        }

        private void StopIfInBattle(CancellationToken cancellationToken)
        {
            if (_ocr is not null && IsInBattle(cancellationToken))
            {
                throw new HatchStopException("戦闘中なので、始めずに止めました。相手が色違いでないか確かめてください。");
            }
        }
    }
}
