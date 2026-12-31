namespace AutoGameApprication.EggHatching
{
    // フィールドの色違い探しから使う操作。メニュー・ピクニック・戦闘の扱いは孵化と同じものを使う。
    public sealed partial class HatchStepRunner
    {
        /// <summary>ピクニックを開いてすぐ終わる。まわりのポケモンが入れ替わる。</summary>
        public void RefreshFieldPokemon(CancellationToken cancellationToken)
        {
            StartPicnic(cancellationToken);
            QuitPicnicIfOpen(cancellationToken);
        }

        /// <summary>
        /// 戦闘になったら、逃げずに HatchStopException で止める。相手が色違いかは見分けられず、逃げるといなくなるため。
        /// </summary>
        public bool StopOnBattle { get; init; }

        /// <summary>戦闘中なら逃げる（StopOnBattle なら止める）。</summary>
        public void HandleBattle(CancellationToken cancellationToken) => EscapeIfInBattle(cancellationToken);

        /// <summary>途中で止まった時に、開いている画面を閉じてフィールドへ戻す。</summary>
        public void ReturnToField(CancellationToken cancellationToken)
        {
            RecoverToField(cancellationToken);
            QuitPicnicIfOpen(cancellationToken);
        }
    }
}
