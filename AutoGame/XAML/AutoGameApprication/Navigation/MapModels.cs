using System.Text.Json.Serialization;
using AutoGameApprication.Controller;

namespace AutoGameApprication.Navigation
{
    // マップ移動で使う設定とデータ。WPF・コントローラー接続に依存しないので、VisionCheck のシミュレーションからも使える。

    /// <summary>移動が予定どおりに進まなかったとき（目的地が見つからない、チェックポイントの画面にならない等）。</summary>
    public sealed class NavigationException : Exception
    {
        public NavigationException(string message) : base(message)
        {
        }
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

        /// <summary>
        /// 実際に押す縮尺そろえ。設定が空なら、SV で左から 2 番目の縮尺になる「ZL*4, ZR」（全体図まで縮小してから 1 段拡大）。
        /// </summary>
        [JsonIgnore]
        public List<TimedButton> EffectiveZoomSequence => ZoomSequence.Count > 0 ? ZoomSequence : DefaultZoomSequence();

        /// <summary>SV の左から 2 番目の縮尺にする既定の並び（ZL*4, ZR）。</summary>
        public static List<TimedButton> DefaultZoomSequence() =>
            Enumerable.Repeat(SwitchButton.ZL, 4).Append(SwitchButton.ZR)
                .Select(button => new TimedButton { Button = button, PressMilliseconds = 100, WaitAfterMilliseconds = 350 })
                .ToList();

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
        /// アイコンを探す範囲（マップの枠の内側）。枠の外はフィールドの映像なので探さない。
        /// 既定値は SV のマップ画面（1280x720 で x=164〜1116, y=136〜600）。
        /// </summary>
        public int SearchX { get; set; } = 164;
        public int SearchY { get; set; } = 136;
        public int SearchWidth { get; set; } = 952;
        public int SearchHeight { get; set; } = 464;

        /// <summary>
        /// マップの動いた量を測る範囲。左の縦のボタン列と左上の縮尺表示はマップと一緒に動かないので除く。
        /// </summary>
        public int ShiftX { get; set; } = 264;
        public int ShiftY { get; set; } = 180;
        public int ShiftWidth { get; set; } = 852;
        public int ShiftHeight { get; set; } = 420;

        /// <summary>動いた量を測るとき、カーソルと地名の札がある中央を除く範囲（幅・高さ）。</summary>
        public int CursorExcludeWidth { get; set; } = 280;
        public int CursorExcludeHeight { get; set; } = 240;

        /// <summary>そらをとぶアイコンの一致度（0〜1）がこの値以上なら、アイコンがあるとみなす。</summary>
        public double IconMatchThreshold { get; set; } = 0.7;

        /// <summary>アイコン見本を何倍にして探すか（キャプチャの大きさの違いを吸収する）。</summary>
        public List<double> IconScales { get; set; } = new() { 0.9, 1.0, 1.1 };

        /// <summary>カーソルを合わせた後、登録した目的地の画像との一致度（0〜1）がこの値以上なら目的地とみなす。</summary>
        public double MatchThreshold { get; set; } = 0.6;

        /// <summary>カーソルと目的地の距離がこの画素数以下になったら到着とみなす。</summary>
        public int Tolerance { get; set; } = 8;

        /// <summary>スティックを倒した後、マップの動きが止まるまで待つ時間。</summary>
        public int SettleMilliseconds { get; set; } = 250;

        /// <summary>
        /// true なら、スティックを離した後、決まった時間（SettleMilliseconds）ではなく画面の動きが止まるまで待ってから位置を測る。
        /// 入力・映像の遅れやマップの滑り込みで、動いている途中の画面を測らないようにする。
        /// </summary>
        public bool WaitUntilStill { get; set; } = true;

        /// <summary>続けて取った 2 枚の画面の違い（ぼかした明るさの平均差）がこれ未満なら「止まった」とみなす。</summary>
        public double StillThreshold { get; set; } = 0.8;

        /// <summary>画面が止まるのを待つ最長の時間。</summary>
        public int StillMaxMilliseconds { get; set; } = 1500;

        /// <summary>カーソルの見本（MapIcons/cursol.png）との一致度がこの値以上なら、そこにカーソルがあるとみなす。</summary>
        public double CursorMatchThreshold { get; set; } = 0.6;

        /// <summary>カーソルの輪の内側の半径（1280x720 基準）。ゲームではアイコンがこの中に入れば選べ、名前の札が出る。</summary>
        public double CursorRingRadius { get; set; } = 24;

        /// <summary>カーソルの周りこの画素数以内にそらをとぶアイコンが見えれば、それにカーソルを合わせる。</summary>
        public double CursorSnapRadius { get; set; } = 70;

        /// <summary>目的地の近くで、札（アイコンの上に出る名前の吹き出し）の名前を確かめるアイコンの数の上限。0 なら確かめない。</summary>
        public int NameCheckCandidates { get; set; } = 5;

        /// <summary>カーソルをアイコンに合わせてから、札が出るのを待つ時間。</summary>
        public int PopupWaitMilliseconds { get; set; } = 350;

        /// <summary>札は白い吹き出しが見えるときだけ読む（地図の白い地名を読まない）。吹き出しの見た目が違って読めないときは false にする。</summary>
        public bool RequirePopupBox { get; set; } = true;

        /// <summary>札を読む範囲（カーソルからの位置、1280x720 基準）。SV では札はカーソルの上 100px ほどに出る。</summary>
        public int PopupOffsetX { get; set; } = -260;
        public int PopupOffsetY { get; set; } = -140;
        public int PopupWidth { get; set; } = 520;
        public int PopupHeight { get; set; } = 90;

        /// <summary>1 つの候補アイコンへカーソルを合わせる動きを何回まで繰り返すか。</summary>
        public int MaxIterations { get; set; } = 60;

        /// <summary>目的地と一致するか確かめる候補アイコンの数の上限。</summary>
        public int MaxCandidates { get; set; } = 8;

        /// <summary>地図を作るとき、1 回に動かす量（動いた量を測る範囲の幅・高さに対する割合、0.1〜0.33）。小さいほど確実で遅い。</summary>
        public double ScanStepRatio { get; set; } = 0.3;

        /// <summary>地図を作るときにスティックを倒す回数の上限（無限に動き続けないための安全装置）。</summary>
        public int ScanMaxPulses { get; set; } = 600;

        /// <summary>地図（全体画像）を何分の 1 に縮めて持つか。今の画面が地図のどこかを探すのに使う。</summary>
        public int AtlasScale { get; set; } = 4;

        /// <summary>今の画面が地図のどこかを探したときの一致度（0〜1）がこの値未満なら、地図を使わずに探す。</summary>
        public double LocalizeThreshold { get; set; } = 0.45;

        /// <summary>
        /// 地図画像（VisionTemplates/SV/map_clickable.png）の 1px が、マップ画面（1280x720 基準）の何 px か。
        /// 縮尺そろえで決まる。サンプル画像では ZL*4, ZR（左から 2 番目の縮尺）で約 2.2、ZL*4, ZR*2（3 番目）で約 4.4。
        /// 2 番目の縮尺はエリア名・町の名前が出るので、それを読んで進み具合を確かめながら動かせる。
        /// </summary>
        public double ReferenceScale { get; set; } = 2.2;

        /// <summary>
        /// 目的地の近くに着いたら押すボタン（仕上げの拡大）。2 番目の縮尺は地図画像と合わせたときのずれが大きいので、
        /// 1 段拡大してから位置を合わせ直し、アイコンにカーソルを合わせる。空なら拡大しない。
        /// </summary>
        public List<TimedButton> ReferenceFinalZoom { get; set; } = new()
        {
            new TimedButton { Button = SwitchButton.ZR, PressMilliseconds = 100, WaitAfterMilliseconds = 600 }
        };

        /// <summary>仕上げの拡大の後の、地図画像の 1px がマップ画面の何 px か（3 番目の縮尺で約 4.4）。ReferenceScale の 1.3 倍以下なら拡大しない。</summary>
        public double ReferenceFinalScale { get; set; } = 4.4;

        /// <summary>
        /// 出発する前に、マップを一番縮小（全体図）してプレイヤーのアイコン（MapIcons/player.png）を探し、現在地を調べるか。
        /// マップは開いた直後はプレイヤーの現在地にカーソルがあるので、その場所を出発点にする。
        /// </summary>
        public bool ReferenceFindPlayer { get; set; } = true;

        /// <summary>全体図にするボタン（多めに押しても一番縮小で止まる）。</summary>
        public List<TimedButton> ReferenceOverviewZoom { get; set; } = new()
        {
            new TimedButton { Button = SwitchButton.ZL, PressMilliseconds = 100, WaitAfterMilliseconds = 350 },
            new TimedButton { Button = SwitchButton.ZL, PressMilliseconds = 100, WaitAfterMilliseconds = 350 },
            new TimedButton { Button = SwitchButton.ZL, PressMilliseconds = 100, WaitAfterMilliseconds = 600 }
        };

        /// <summary>全体図から移動に使う縮尺へ戻すボタン。縮尺そろえが ZR で終わっていれば、その ZR の回数を使うので、これは使わない。</summary>
        public List<TimedButton> ReferenceOverviewReturn { get; set; } = new()
        {
            new TimedButton { Button = SwitchButton.ZR, PressMilliseconds = 100, WaitAfterMilliseconds = 600 }
        };

        /// <summary>全体図でプレイヤーのアイコンの一致度（0〜1）がこの値以上なら、その場所を現在地とみなす。</summary>
        public double PlayerMatchThreshold { get; set; } = 0.6;

        /// <summary>何回スティックを倒すごとに、画面のエリア名・町の名前を読んで今の位置が合っているか確かめるか（0 なら読まない）。</summary>
        public int ReferenceLabelCheckInterval { get; set; } = 3;

        /// <summary>ReferenceScale の前後どこまで倍率を変えて探すか（0.06 = ±6%）。キャプチャボードによる大きさの違いを吸収する。</summary>
        public double ReferenceScaleTolerance { get; set; } = 0.06;

        /// <summary>今のマップ画面を地図画像から探したときの一致度（0〜1）がこの値以上なら、その場所とみなす。</summary>
        public double ReferenceLocateThreshold { get; set; } = 0.55;

        /// <summary>
        /// マップを開いた直後に地図画像全体から探したとき、1 番目と 2 番目に良い場所の一致度の差がこの値未満なら、
        /// 似た場所と取り違えているかもしれないので使わない（縮尺が合っていないときも小さくなる）。
        /// </summary>
        public double ReferenceMarginThreshold { get; set; } = 0.04;

        /// <summary>目的地のエリアへ向かうとき・目的地の近くへ向かうときに、スティックを倒す回数の上限。</summary>
        public int ReferenceTravelMaxPulses { get; set; } = 60;

        /// <summary>
        /// カーソルを合わせた後に押すボタン。実機では A で「そらをとぶ・目的地に設定する・やめる」のメニュー、
        /// A で「そらをとぶ」を選ぶと「はい・いいえ」の確認、A で「はい」の 3 回。
        /// </summary>
        public List<TimedButton> ConfirmSequence { get; set; } = DefaultConfirmSequence();

        /// <summary>
        /// そらをとぶの前に、マップを開いた直後（縮尺を変える前）に左スティックを上下左右へ倒して近くの札を確かめる時間（ミリ秒）。
        /// 0 なら確かめない。
        /// </summary>
        public int NearbyNudgeMilliseconds { get; set; } = 50;

        public static List<TimedButton> DefaultConfirmSequence() => new()
        {
            new TimedButton { Button = SwitchButton.A, WaitAfterMilliseconds = 1200 },
            new TimedButton { Button = SwitchButton.A, WaitAfterMilliseconds = 1000 },
            new TimedButton { Button = SwitchButton.A, WaitAfterMilliseconds = 500 }
        };

        /// <summary>
        /// 古いプロジェクトファイルの項目を直す。そらをとぶの決定が前の既定（A 2 回）のままなら、今の既定（A 3 回）にする。
        /// 自分で変えた値はそのまま。
        /// </summary>
        public void Normalize()
        {
            ConfirmSequence ??= DefaultConfirmSequence();
            bool oldDefault = ConfirmSequence.Count == 2 &&
                ConfirmSequence[0] is { Button: SwitchButton.A, PressMilliseconds: 100, WaitAfterMilliseconds: 1200 } &&
                ConfirmSequence[1] is { Button: SwitchButton.A, PressMilliseconds: 100, WaitAfterMilliseconds: 500 };
            if (oldDefault)
            {
                ConfirmSequence = DefaultConfirmSequence();
            }
        }

        /// <summary>マップ画面が閉じてから、着地して操作できるようになるまで待つ時間。</summary>
        public int ArrivalWaitMilliseconds { get; set; } = 6000;

        /// <summary>マップを開いてからマップ画面と判定されるまでの待ち時間の上限。</summary>
        public int OpenMapTimeoutMilliseconds { get; set; } = 5000;

        /// <summary>ボタンの並びを "ZL*4, ZR" のような書き方にする。</summary>
        public static string FormatButtonSequence(IEnumerable<TimedButton> sequence)
        {
            var groups = new List<(SwitchButton Button, int Count)>();
            foreach (TimedButton timed in sequence)
            {
                if (groups.Count > 0 && groups[^1].Button == timed.Button)
                {
                    groups[^1] = (timed.Button, groups[^1].Count + 1);
                }
                else
                {
                    groups.Add((timed.Button, 1));
                }
            }

            return string.Join(", ", groups.Select(group => group.Count == 1 ? group.Button.ToString() : $"{group.Button}*{group.Count}"));
        }

        // 古いプロジェクトファイルに残っている項目（今は使わない）。読み込みでエラーにしないため受け取る。
        public int? SearchPulses { get; set; }
        public int? SearchPulseMilliseconds { get; set; }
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

        /// <summary>登録したときにカーソルの周りを切り出したグレースケール画像（PNG）。カーソルをアイコンに合わせた後の確認に使う。</summary>
        public byte[] TemplatePng { get; set; } = Array.Empty<byte>();

        /// <summary>地図上の位置（地図を作ってから登録したときだけ入る）。</summary>
        public double? MapX { get; set; }
        public double? MapY { get; set; }

        /// <summary>地図のアイコン番号（登録したときにカーソルが合っていたアイコン）。</summary>
        public int? IconId { get; set; }

        /// <summary>地図を九等分したブロック番号（1〜9、左上が 1、右下が 9）。</summary>
        public int? Block { get; set; }

        /// <summary>地図画像（map_clickable.png）上の位置。地図画像から選んで登録したときに入る。</summary>
        public double? ReferenceX { get; set; }
        public double? ReferenceY { get; set; }

        /// <summary>地図画像で判定したエリア名（例: 南6番エリア）。</summary>
        public string? Area { get; set; }

        /// <summary>着いた後に続けて再生するルートの名前（省略可）。</summary>
        public string? RouteAfterArrival { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.Now;

        [JsonIgnore]
        public bool HasMapPosition => MapX.HasValue && MapY.HasValue;

        [JsonIgnore]
        public bool HasReferencePosition => ReferenceX.HasValue && ReferenceY.HasValue;

        public override string ToString()
        {
            string place = HasReferencePosition
                ? $" [{Area ?? "エリア不明"}・地図画像 {ReferenceX:F0},{ReferenceY:F0}]"
                : IconId is int id ? $" [アイコン{id}・ブロック{Block}]" : HasMapPosition ? $" [ブロック{Block}]" : " [地図なし]";
            return string.IsNullOrWhiteSpace(RouteAfterArrival) ? Name + place : $"{Name}{place}（着いたら「{RouteAfterArrival}」）";
        }
    }

    /// <summary>
    /// マップ全体を走査して作った地図。そらをとぶアイコンの位置と、今の画面が地図のどこかを探すための縮小画像を持つ。
    /// 座標は「地図座標」: 走査した範囲の左上を (0, 0) とし、1280x720 基準の画素で数える。
    /// </summary>
    public sealed class MapAtlas
    {
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        /// <summary>作ったときの縮尺そろえ（ZL*4, ZR など）。違う縮尺では使えないので確認に使う。</summary>
        public string ZoomSequence { get; set; } = string.Empty;

        /// <summary>地図全体の大きさ（地図座標）。</summary>
        public int Width { get; set; }
        public int Height { get; set; }

        /// <summary>地図全体の縮小画像（グレースケール PNG、Scale 分の 1）。</summary>
        public int Scale { get; set; } = 4;
        public byte[] OverviewPng { get; set; } = Array.Empty<byte>();

        public List<MapIcon> Icons { get; set; } = new();

        /// <summary>
        /// マップを左上の端まで動かしたときの View（地図座標 = 画面座標 + View）。原点合わせに使う。
        /// 古い地図には無い（null）。
        /// </summary>
        public double? CornerViewX { get; set; }
        public double? CornerViewY { get; set; }

        /// <summary>手動の地図作成で、通常の 1 回の移動（1 マス）で地図が動く量（px）。小数のマスを出すのに使う。</summary>
        public double? GridPixelsX { get; set; }

        public double? GridPixelsY { get; set; }

        /// <summary>1 マスに倒す時間（ms）。地図作成で使った「通常」の時間。</summary>
        public int GridStepMilliseconds { get; set; } = 50;

        /// <summary>札の名前を読んだアイコンの数。</summary>
        public int NamedCount => Icons.Count(icon => !string.IsNullOrWhiteSpace(icon.Name));

        /// <summary>名前が name と同じ（札の読み違いを少し許す）アイコン。無ければ null。</summary>
        public MapIcon? FindNamed(string name) =>
            Icons.FirstOrDefault(icon => icon.Name is { Length: > 0 } iconName && MapReference.NormalizeLabel(iconName) == MapReference.NormalizeLabel(name))
            ?? (MapNames.Best(name, Icons.Select(icon => icon.Name).OfType<string>().Where(iconName => iconName.Length > 0)) is string best
                ? Icons.First(icon => icon.Name == best)
                : null);

        /// <summary>地図を九等分したブロック番号（1〜9、左上が 1、右下が 9）。</summary>
        public int BlockOf(double x, double y)
        {
            int column = Width <= 0 ? 0 : Math.Clamp((int)(x * 3 / Width), 0, 2);
            int row = Height <= 0 ? 0 : Math.Clamp((int)(y * 3 / Height), 0, 2);
            return row * 3 + column + 1;
        }

        public MapIcon? FindIcon(int? id) => id is int value ? Icons.FirstOrDefault(icon => icon.Id == value) : null;

        public MapIcon? NearestIcon(double x, double y, double maxDistance) =>
            Icons.Where(icon => icon.DistanceTo(x, y) <= maxDistance).MinBy(icon => icon.DistanceTo(x, y));

        /// <summary>ブロックごとのアイコン数（"1:3 2:0 …"）。</summary>
        public string DescribeBlocks() =>
            string.Join(" ", Enumerable.Range(1, 9).Select(block => $"{block}:{Icons.Count(icon => icon.Block == block)}"));

        public override string ToString() =>
            $"アイコン {Icons.Count} 個（名前あり {NamedCount} 個）, {Width}x{Height}, {CreatedAt:yyyy/MM/dd HH:mm}";
    }

    /// <summary>地図上のそらをとぶアイコン 1 つ。</summary>
    /// <summary>スティックを 1 回倒す操作（倒す向き 0〜255、0x80 が中央。倒す時間 ms）。</summary>
    public sealed class MapStep
    {
        public byte X { get; set; } = 0x80;
        public byte Y { get; set; } = 0x80;
        public int Milliseconds { get; set; }

        public override string ToString() => $"({X},{Y})×{Milliseconds}ms";
    }

    public sealed class MapIcon
    {
        public int Id { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public int Block { get; set; }

        /// <summary>見つけたアイコン見本の名前（pokecenter, fly など）。</summary>
        public string Kind { get; set; } = string.Empty;

        public double Score { get; set; }

        /// <summary>走査中に何回見えたか。</summary>
        public int Seen { get; set; }

        /// <summary>カーソルを合わせたときの札（名前の吹き出し）の文字。読んでいなければ null。手で直してもよい。</summary>
        public string? Name { get; set; }

        /// <summary>
        /// 左上の原点からこのアイコンまでの操作手順（覚えた道順）。そらをとぶでここへ着いたとき・手動で登録したときに覚え、
        /// 次からは原点合わせの後にこの手順をそのまま流して向かう。無ければ null。
        /// </summary>
        public List<MapStep>? RouteFromOrigin { get; set; }

        /// <summary>手動の地図作成での座標（左上 = 0, 0。通常の 1 回の移動 = 1 マス。細かい位置は小数）。</summary>
        public double? GridX { get; set; }

        public double? GridY { get; set; }

        public double DistanceTo(double x, double y) => Math.Sqrt((X - x) * (X - x) + (Y - y) * (Y - y));

        public override string ToString() => $"#{Id} ({X:F0}, {Y:F0}) ブロック{Block} {Kind}{(string.IsNullOrWhiteSpace(Name) ? "" : $" 「{Name}」")}" +
                                             (GridX is double gx && GridY is double gy ? $" マス ({gx:0.#}, {gy:0.#})" : "");
    }
}
