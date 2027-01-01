using AutoGameApprication.Automation;

namespace AutoGameApprication.EggHatching
{
    /// <summary>親が、全部のボックスにも手持ちにもいなかったとき（2 回探しても見つからない）。</summary>
    public sealed class ParentNotFoundException : HatchStopException
    {
        public ParentNotFoundException(string message) : base(message)
        {
        }
    }

    // 色違いが出た後、予約された次のポケモンに切りかえて続ける。
    // 前のポケモンのタマゴと混ざらないよう、残りのタマゴを全部かえしてから切りかえる。
    public sealed partial class HatchStepRunner
    {
        /// <summary>次のポケモンが予約されているか。工程を実行するスレッドから呼ばれる。</summary>
        public Func<bool>? HasNextTarget { get; set; }

        /// <summary>予約を取り出して孵化の設定に書きこみ、説明を返す。予約が無ければ null。工程を実行するスレッドから呼ばれる。</summary>
        public Func<string?>? TakeNextTarget { get; set; }

        /// <summary>残りのタマゴをかえし終わったら、予約された次のポケモンに切りかえる（欲しい色違いが出た後）。</summary>
        public bool SwitchWhenEggsRunOut { get; set; }

        /// <summary>始める前に、開いたままの画面（ボックスや会話）を閉じる。色違いなどで止まった所から、離れた所の指示で始める時に使う。</summary>
        public bool CloseScreensFirst { get; set; }

        /// <summary>全部のボックスを探しても親がいなかった回数（続けて）。</summary>
        private int _parentSearchMisses;

        /// <summary>ボックスを指定していない親が見つかったボックス（親の呼び名 → 0 始まりの番号）。孵化用のポケモンが無い時に、親を戻す先にする。</summary>
        private readonly Dictionary<string, int> _foundParentBoxes = new();

        /// <summary>
        /// タマゴが無くなった時に、ゲームのレポートを書いてから、次のポケモンへ切りかえる。切りかえたら true。
        /// レポートが書けたか確かめられなければ、予約は残したまま止まる。
        /// </summary>
        private bool TrySwitchToNext(CancellationToken cancellationToken)
        {
            if (!SwitchWhenEggsRunOut || HasNextTarget?.Invoke() != true)
            {
                return false;
            }

            WriteReportOrStop(cancellationToken);
            if (TakeNextTarget?.Invoke() is not { } next)
            {
                return false;
            }

            _log($"残りのタマゴをかえし終わったので、次のポケモン {next} に切りかえて、町へ移動するところから続けます。");
            SwitchWhenEggsRunOut = false;
            FinishWhenEggsRunOut = false;
            _noInternationalPair = false;
            _parentSearchMisses = 0;
            _foundParentBoxes.Clear();
            _eggBoxOffset = 0;
            return true;
        }

        /// <summary>
        /// 親がボックスにも手持ちにもいなかった時の例外。1 回目は名前の読み違いかもしれないので工程をやり直し、
        /// 全部のボックスを 2 回探してもいなければ、画面を閉じて「いない」と知らせて止まる。
        /// </summary>
        private HatchStepException ParentMissing(string message, string parent, bool searchedAllBoxes, CancellationToken cancellationToken)
        {
            if (!searchedAllBoxes || ++_parentSearchMisses < 2)
            {
                return new HatchStepException(message);
            }

            CloseToField(cancellationToken);
            return new ParentNotFoundException($"「{parent}」は、全部のボックスと手持ちを 2 回探しましたが、いませんでした。");
        }
    }
}
