using System.Text.Json.Serialization;
using AutoGameApprication.Automation;
using AutoGameApprication.Controller;

namespace AutoGameApprication.Navigation
{
    /// <summary>
    /// キャラクター移動の設定（プロジェクトファイルに保存する）。
    /// ・目的地: マップ画面で登録した場所。マップを開いてそこへカーソルを合わせ、「そらをとぶ」で向かう。
    /// ・ルート: 手動操作を記録したもの。着いた後の町の中の移動（ポケセン → レストランなど）に使う。
    /// </summary>
    public sealed class NavigationSettings
    {
        public List<MapDestination> Destinations { get; set; } = new();
        public List<MovementRoute> Routes { get; set; } = new();
        public MapNavigationOptions Map { get; set; } = new();

        public MovementRoute? FindRoute(string? name) =>
            string.IsNullOrWhiteSpace(name)
                ? null
                : Routes.FirstOrDefault(route => string.Equals(route.Name, name, StringComparison.Ordinal));

        public MapDestination? FindDestination(string? name) =>
            string.IsNullOrWhiteSpace(name)
                ? null
                : Destinations.FirstOrDefault(destination => string.Equals(destination.Name, name, StringComparison.Ordinal));
    }

    /// <summary>
    /// マップ画面の動き方の設定。ゲームの仕様に合わせて変えられるようにしている（実機で要確認の値）。
    /// 座標はすべて 1280x720 に縮小・拡大したキャプチャ画像上の値。
    /// </summary>
    public sealed class MapNavigationOptions
    {
        /// <summary>マップを開くボタン。未設定ならゲームタイトルのコントローラー設定の "Map"（SV は Y）を使う。</summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public SwitchButton? OpenMapButton { get; set; }

        /// <summary>
        /// マップを開いた後に押すボタンの並び。登録したときと同じ縮尺にそろえるために使う。
        /// SV は ZL で縮小・ZR で拡大し、一番縮小すると全体図（カーソルなし）になるので、
        /// 例えば「ZL を何回か押して全体図にしてから ZR を 1 回」で毎回同じ縮尺になる。
        /// </summary>
        public List<TimedButton> ZoomSequence { get; set; } = new();

        /// <summary>マップのカーソル（選んでいる場所）の位置。SV はカーソルが画面中央に固定され、マップの方が動く想定。</summary>
        public int CursorX { get; set; } = 640;
        public int CursorY { get; set; } = 360;

        /// <summary>目的地として切り出す画像の一辺。</summary>
        public int TemplateSize { get; set; } = 200;

        /// <summary>切り出した画像の中央で、照合に使わない正方形の一辺（カーソルのアイコンが映り込む部分）。</summary>
        public int CursorHoleSize { get; set; } = 90;

        /// <summary>
        /// 切り出した画像の上端から、照合に使わない行数。SV はカーソルがそらをとぶ場所に合うと、
        /// カーソルの上に地名の札（例: ベイクタウン）が出るので、その部分を除く。
        /// </summary>
        public int LabelMaskHeight { get; set; } = 32;

        /// <summary>
        /// 目的地を探す範囲（マップの枠の内側）。枠の外はフィールドの映像なので探さない。
        /// 既定値は SV のマップ画面（1280x720 で x=164〜1116, y=136〜600）。
        /// </summary>
        public int SearchX { get; set; } = 164;
        public int SearchY { get; set; } = 136;
        public int SearchWidth { get; set; } = 952;
        public int SearchHeight { get; set; } = 464;

        /// <summary>目的地が画面内に見つからないとき、マップを動かして探す回数（0 なら探さずに止める）。</summary>
        public int SearchPulses { get; set; } = 24;

        /// <summary>探すときに 1 回スティックを倒す時間。</summary>
        public int SearchPulseMilliseconds { get; set; } = 350;

        /// <summary>目的地画像との一致度（0〜1）がこの値未満なら「見つからない」として止める。</summary>
        public double MatchThreshold { get; set; } = 0.6;

        /// <summary>カーソルと目的地の距離がこの画素数以下になったら到着とみなす。</summary>
        public int Tolerance { get; set; } = 8;

        /// <summary>スティックを倒した後、マップの動きが止まるまで待つ時間。</summary>
        public int SettleMilliseconds { get; set; } = 250;

        /// <summary>カーソル合わせを何回まで繰り返すか。</summary>
        public int MaxIterations { get; set; } = 60;

        /// <summary>カーソルを合わせた後に押すボタン（そらをとぶの決定と確認）。</summary>
        public List<TimedButton> ConfirmSequence { get; set; } = new()
        {
            new TimedButton { Button = SwitchButton.A, WaitAfterMilliseconds = 1200 },
            new TimedButton { Button = SwitchButton.A, WaitAfterMilliseconds = 500 }
        };

        /// <summary>マップ画面が閉じてから、着地して操作できるようになるまで待つ時間。</summary>
        public int ArrivalWaitMilliseconds { get; set; } = 6000;

        /// <summary>マップを開いてからマップ画面と判定されるまでの待ち時間の上限。</summary>
        public int OpenMapTimeoutMilliseconds { get; set; } = 5000;
    }

    public sealed class TimedButton
    {
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public SwitchButton Button { get; set; } = SwitchButton.A;

        public int PressMilliseconds { get; set; } = 100;
        public int WaitAfterMilliseconds { get; set; } = 500;
    }

    /// <summary>マップ画面で登録した目的地。</summary>
    public sealed class MapDestination
    {
        public string Name { get; set; } = string.Empty;

        /// <summary>登録したときにカーソルの周りを切り出したグレースケール画像（PNG）。</summary>
        public byte[] TemplatePng { get; set; } = Array.Empty<byte>();

        /// <summary>着いた後に続けて再生するルートの名前（省略可）。</summary>
        public string? RouteAfterArrival { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.Now;

        public override string ToString() =>
            string.IsNullOrWhiteSpace(RouteAfterArrival) ? Name : $"{Name}（着いたら「{RouteAfterArrival}」）";
    }

    /// <summary>記録したルート（手動操作の並び）。</summary>
    public sealed class MovementRoute
    {
        public string Name { get; set; } = string.Empty;
        public List<RouteStep> Steps { get; set; } = new();
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        [JsonIgnore]
        public TimeSpan TotalInputTime => TimeSpan.FromMilliseconds(
            Steps.Where(step => step.Kind == RouteStepKind.Input).Sum(step => (long)step.DurationMilliseconds));

        [JsonIgnore]
        public int CheckpointCount => Steps.Count(step => step.Kind != RouteStepKind.Input);

        public override string ToString() =>
            $"{Name}（{TotalInputTime.TotalSeconds:F1}秒, チェック{CheckpointCount}か所）";
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum RouteStepKind
    {
        /// <summary>コントローラーの入力をそのまま DurationMilliseconds の間送る。</summary>
        Input,

        /// <summary>画面判定が Screen になるまで待つ。TimeoutMilliseconds を過ぎたら止める。</summary>
        WaitScreen,

        /// <summary>画面が記録時の画像（ImagePng）と似た画面になるまで待つ。TimeoutMilliseconds を過ぎたら止める。</summary>
        WaitImage
    }

    /// <summary>ルートの 1 ステップ。JSON で手直ししやすいよう、種類ごとに使う項目だけを持つ 1 つのクラスにしている。</summary>
    public sealed class RouteStep
    {
        public RouteStepKind Kind { get; set; }

        // ---- Input ----
        public int DurationMilliseconds { get; set; }
        public ushort Buttons { get; set; }
        public byte Hat { get; set; } = SwitchButtonExtensions.HatNone;
        public byte LeftX { get; set; } = 0x80;
        public byte LeftY { get; set; } = 0x80;
        public byte RightX { get; set; } = 0x80;
        public byte RightY { get; set; } = 0x80;

        // ---- WaitScreen / WaitImage ----
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public GameScreen Screen { get; set; }

        /// <summary>WaitImage で比べる画面（ImageCheckpoint.Width x Height のグレースケール PNG）。</summary>
        public byte[]? ImagePng { get; set; }

        /// <summary>WaitImage の一致度のしきい値（0〜1）。</summary>
        public double Threshold { get; set; } = 0.6;

        public int TimeoutMilliseconds { get; set; } = 10000;

        public string? Note { get; set; }

        [JsonIgnore]
        public bool IsNeutral =>
            Buttons == 0 && Hat == SwitchButtonExtensions.HatNone &&
            LeftX == 0x80 && LeftY == 0x80 && RightX == 0x80 && RightY == 0x80;

        public static RouteStep FromReport(byte[] report, int durationMilliseconds) => new()
        {
            Kind = RouteStepKind.Input,
            DurationMilliseconds = durationMilliseconds,
            Buttons = (ushort)(report[0] | (report[1] << 8)),
            Hat = report[2],
            LeftX = report[3],
            LeftY = report[4],
            RightX = report[5],
            RightY = report[6]
        };

        public string Describe() => Kind switch
        {
            RouteStepKind.Input => IsNeutral
                ? $"待つ {DurationMilliseconds}ms"
                : $"入力 {DescribeInput()} {DurationMilliseconds}ms",
            RouteStepKind.WaitScreen => $"画面が {Screen} になるまで待つ（最大{TimeoutMilliseconds / 1000.0:F0}秒）",
            RouteStepKind.WaitImage => $"記録時の画面と一致するまで待つ（しきい値{Threshold:F2}, 最大{TimeoutMilliseconds / 1000.0:F0}秒）",
            _ => Kind.ToString()
        };

        private string DescribeInput()
        {
            var parts = new List<string>();
            if (Buttons != 0)
            {
                parts.Add(ControllerButtons.Describe(Buttons));
            }

            if (Hat != SwitchButtonExtensions.HatNone)
            {
                parts.Add($"十字{Hat}");
            }

            if (LeftX != 0x80 || LeftY != 0x80)
            {
                parts.Add($"L({LeftX - 128},{LeftY - 128})");
            }

            if (RightX != 0x80 || RightY != 0x80)
            {
                parts.Add($"R({RightX - 128},{RightY - 128})");
            }

            return string.Join(" ", parts);
        }
    }
}
