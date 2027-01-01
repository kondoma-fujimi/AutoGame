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
    // 手持ちにタマゴがあると、ほかの操作で歩いている間に孵って色違いを見落とすので、かえして色違いを確かめてから止まる。
    public sealed partial class HatchStepRunner
    {
        /// <summary>切りのいい所で止まるよう頼まれているか。工程を実行するスレッドから呼ばれる。</summary>
        public Func<bool>? PauseRequested { get; set; }

        private bool IsPauseRequested => PauseRequested?.Invoke() == true;

        /// <summary>この工程の前なら止まれるか（ピクニック中・孵化の途中・色違いの確認の前は止まらない）。</summary>
        private static bool CanPauseBefore(GameState state) => state is
            GameState.FlyToTown or GameState.GatherParents or GameState.GetEggPower or GameState.StartPicnic or
            GameState.SetupParty or GameState.PrepareHatching or GameState.RefillEgg;

        /// <summary>頼まれていれば HatchPausedException で止まる。手持ちにタマゴがあれば止まらず、それをかえすための工程を返す。</summary>
        private GameState PauseOrContinue(GameState state, CancellationToken cancellationToken)
        {
            if (!CanPauseBefore(state) || !IsPauseRequested)
            {
                return state;
            }

            QuitPicnicIfOpen(cancellationToken);
            if (CountEggsInParty(cancellationToken) == 0)
            {
                throw new HatchPausedException();
            }

            _log("切りかえを頼まれましたが、手持ちにタマゴがあるので、かえして色違いを確かめてから止まります。");
            return state is GameState.FlyToTown or GameState.GatherParents or GameState.GetEggPower or GameState.StartPicnic
                ? GameState.SetupParty
                : state;
        }

        /// <summary>離れた所の指示で始める前の画面の片付け。戦闘中なら、相手が色違いかもしれないので、逃げずに止まる。</summary>
        private void CloseScreensBeforeStart(CancellationToken cancellationToken)
        {
            if (_ocr is not null && IsInBattle(cancellationToken))
            {
                throw new HatchStopException("戦闘中なので、始めずに止めました。相手が色違いでないか確かめてください。");
            }

            RecoverToField(cancellationToken);
        }
    }
}
