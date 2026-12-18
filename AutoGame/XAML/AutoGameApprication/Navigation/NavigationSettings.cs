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

        /// <summary>マップ全体を走査して作った地図（そらをとぶアイコンの位置）。まだ作っていなければ null。</summary>
        public MapAtlas? Atlas { get; set; }

        public MovementRoute? FindRoute(string? name) =>
            string.IsNullOrWhiteSpace(name)
                ? null
                : Routes.FirstOrDefault(route => string.Equals(route.Name, name, StringComparison.Ordinal));

        public MapDestination? FindDestination(string? name) =>
            string.IsNullOrWhiteSpace(name)
                ? null
                : Destinations.FirstOrDefault(destination => string.Equals(destination.Name, name, StringComparison.Ordinal));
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
