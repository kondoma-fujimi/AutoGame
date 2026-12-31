# AutoGameApprication の構成と処理フロー

`AutoGame/XAML/AutoGameApprication` は、Switch の画面をキャプチャボードで取り込み、Raspberry Pi Pico 経由でコントローラー入力を送る WPF アプリ（.NET 8, `net8.0-windows`）です。
この資料は、2026/12/19 時点（PR 15 マージ後、`VisionTemplates/SV` へのフォルダ整理後）のソースをもとにまとめています。

## 1. フォルダ構成

```text
AutoGameApprication/
├─ App.xaml / App.xaml.cs          起動（StartupUri = MenuWindow.xaml）
├─ AppLog.cs                       アプリ全体のログ（メモリに保持・ファイル保存）
├─ GameSettings.cs                 プロジェクト設定（プロジェクトファイルにそのまま保存）
├─ SwitchController.cs             Pico へ 8 バイトの HID レポートを送るシリアル通信
├─ CaptureDeviceEnumerator.cs      キャプチャデバイスの一覧（DirectShow）
├─ EggHatch.cs                     旧孵化処理の入口（現在はほぼ空）
│
├─ MenuWindow.xaml(.cs)            最初のメニュー画面
├─ ProjectSelectionWindow.xaml(.cs) プロジェクトの選択・新規作成
├─ NewProjectWindow.xaml(.cs)      新規プロジェクト（名前・ゲームタイトル）
├─ ComPortSelectionWindow.xaml(.cs) COM ポートの選択
├─ MainWindow.xaml(.cs)            ゲーム画面（キャプチャ映像の表示）
├─ ControlWindow.xaml(.cs)         操作パネル（Capture board・Pad・AUTO・移動・メニュー）
├─ AutoGameWindow.xaml(.cs)        AUTO（自動孵化）の設定と開始・終了
│
├─ Automation/                     自動孵化の実行基盤（4 スレッド構成）
│   ├─ AutomationModels.cs         GameState・操作コマンド・SharedGameState
│   ├─ VisionModels.cs             GameScreen・VisionResult・FramePacket・IVisionAnalyzer
│   ├─ AutomationRuntime.cs        4 サービスとキューをまとめて起動・停止
│   ├─ CaptureService.cs           Capture スレッド（IFrameSource から読む）
│   ├─ VisionService.cs            Vision スレッド・OpenCvVisionAnalyzer（予備の解析）
│   ├─ StateMachineService.cs      StateMachine スレッド（HatchStateMachine を回す）
│   ├─ HatchStateMachine.cs        自動孵化の状態遷移ロジック（スレッド非依存）
│   ├─ ControllerService.cs        Controller スレッド（コマンドを順に実行）
│   ├─ Simulation.cs               実機なしの確認用（SyntheticFrameSource など）
│   └─ Vision/
│       ├─ ScreenTemplateCatalog.cs  templates.json と画像の読み込み
│       ├─ TemplateVisionAnalyzer.cs 画面判定（テンプレートマッチング）・カーソル位置
│       └─ GameTitleDetector.cs      タイトル画面・HOME アイコンからゲームタイトルを判定
│
├─ Controller/
│   ├─ SwitchButton.cs             ボタンの列挙と HID のビット・HAT 値への変換
│   └─ GameControllerProfile.cs    ゲームごとのボタン割り当て（GameTitles/*.json）
│
├─ Navigation/                     キャラクター移動（そらをとぶ・ルート記録再生）
│   ├─ NavigationWindow.xaml(.cs)  移動の画面（目的地・ルート・地図）
│   ├─ NavigationRunner.cs         FlyTo / ScanMap / PlayRoute / GoTo の実行
│   ├─ MapNavigator.cs             マップ画面での地図作り・カーソル合わせ
│   ├─ MapVision.cs                そらをとぶアイコンの検出・移動量の測定・地図の合成
│   ├─ MapModels.cs                地図・目的地・オプション・NavigationException
│   ├─ NavigationImages.cs         画像の正規化・切り出し・チェックポイント比較
│   ├─ NavigationSettings.cs       目的地とルートの保存形式（RouteStep など）
│   ├─ RouteRecorder.cs            Manual 操作を記録してルートにする
│   └─ README.md                   移動機能の使い方
│
├─ EggHatching/                    孵化メニューの補助画面と設定
│   ├─ EggHatchSettings.cs         孵化設定（ポケモンとボックスの選択）
│   ├─ PokemonPickerWindow.xaml(.cs) ポケモン選択ダイアログ
│   └─ BoxNameEditorWindow.xaml(.cs) ボックス名の編集
│
├─ PokemonData/
│   ├─ PokemonDatabase.cs          図鑑データの読み込み・検索・ドット絵
│   └─ pokemon_db.json
│
├─ Projects/ProjectStore.cs        プロジェクトファイルの読み書き・最近使ったプロジェクト
│
├─ Debug/                          Debug ビルドだけに入る画面
│   ├─ ControlWindow.Debug.cs      ControlWindow に Debug メニューを足す
│   ├─ LogWindow.xaml(.cs)         ログ表示
│   ├─ VisionDebugWindow.xaml(.cs) 画面判定・タイトル判定の確認
│   └─ HatchStepDebugWindow.xaml(.cs) 孵化の状態遷移を 1 ステップずつ実行
│
├─ GameTitles/                     ゲームタイトルごとの設定（ボタン割り当て・タイトル判定）
│   ├─ pokemon_sv.json / pokemon_swsh.json / pokemon_bdsp.json
│   ├─ pokemon_legends_arceus.json / pokemon_legends_za.json
│   └─ images/                     タイトル判定用の画像
│
├─ VisionTemplates/                画面判定の見本（ビルド時に出力フォルダへコピー）
│   └─ SV/                         スカーレット・バイオレット用
│       ├─ templates.json          画面ごとのテンプレート位置・しきい値・カーソル定義
│       ├─ mainmenu_header.png / box_temochi.png / map_header.png
│       ├─ picnic_quit.png / restaurant_special.png
│       └─ MapIcons/               そらをとぶアイコン（fly.png, pokecenter.png）
│
├─ VisionTemplates_swsh/           ソード・シールド用（PR 14 で追加。今はアプリから読まれない）
│
├─ AutomationImplementation.md     自動化基盤の実装メモ
└─ Autogame.md                     自動孵化システムの設計案
```

### フォルダ整理（2026/12/19）について

- `VisionTemplates` 直下にあった SV 用の画像・`templates.json`・`MapIcons` を `VisionTemplates/SV/` に移しました。
- コード上の既定フォルダは `ScreenTemplateCatalog.DefaultDirectory`（`<exe のフォルダ>/VisionTemplates/SV`）で、`MapIconTemplate.LoadDefault()` もここの `MapIcons` を読みます。
- フォルダ名は `ScreenTemplateCatalog.DefaultGameFolderName = "SV"` の 1 か所で決めています。ゲームごとに切り替える場合は、ここをプロジェクトのゲームタイトルから決めるように変えます。
- `VisionTemplates_swsh`（PR 14）は、作成者と相談してから `VisionTemplates/SWSH` に統合する予定です。`AutoGameApprication.csproj` は `VisionTemplates\**\*` だけを出力フォルダにコピーするので、今の `VisionTemplates_swsh` はアプリの実行時には使われず、VisionCheck の `eval` でだけ使います。

## 2. 画面遷移

```text
App 起動
  └─ MenuWindow（メニュー）
       └─「ゲーム」ボタン → ProjectSelectionWindow（プロジェクト選択）
            ├─ 新規作成: NewProjectWindow → ComPortSelectionWindow → プロジェクトファイルを保存
            ├─ 開く / ダブルクリック / 参照: ProjectStore.Load
            └─ OpenProject → MainWindow（ゲーム画面）を表示
                 └─ Loaded 時に ControlWindow（操作パネル）を表示
                      ├─ 接続: キャプチャボードの開始・停止（MainWindow.ToggleCapture）
                      ├─ Pad: SwitchController を開き、キーボードで操作
                      ├─ AUTO: AutoGameWindow（孵化設定・Start / End）
                      ├─ 移動 → 目的地・ルート: NavigationWindow
                      ├─ ファイル: プロジェクトを開く・保存・名前を付けて保存・ログを保存
                      └─ Debug（Debug ビルドのみ）: LogWindow / VisionDebugWindow / HatchStepDebugWindow
```

## 3. 各ファイルの処理

### 3.1 起動・共通

| ファイル | 役割と主な処理 |
| --- | --- |
| `App.xaml(.cs)` | `StartupUri` で `MenuWindow` を開くだけです。 |
| `AppLog.cs` | `AppLog.Write` でログを時刻つきでメモリに貯め、`GetEntries` で取り出し、`SaveToFile` で保存します。各スレッドから呼ばれます。 |
| `GameSettings.cs` | プロジェクトの設定です。プロジェクト名、ゲームタイトル（`GameTitles/*.json` の id）、COM ポート、キャプチャデバイス、出力先、孵化設定（`EggHatchSettings`）、移動設定（`NavigationSettings`）を持ち、JSON でそのまま保存します。 |
| `Projects/ProjectStore.cs` | プロジェクトファイルの `Load` / `Save`、既定の保存パス、最近使ったプロジェクト一覧の読み書きをします。 |
| `SwitchController.cs` | COM ポートを開き、20ms ごとに Manual 操作の 8 バイト HID レポートを Pico に送ります。自動操作用に `EnterAutomaticMode` / `SendAutomaticReport` / `ReleaseAutomaticInputs` / `ExitAutomaticMode` があり、ロックで Manual と自動の送信が混ざらないようにしています。 |
| `CaptureDeviceEnumerator.cs` | DirectShow の COM インターフェースでビデオ入力デバイスの一覧（番号・名前・パス）を取り、名前から探します。 |
| `Controller/SwitchButton.cs` | ボタンの列挙と、HID のボタンビット（`ToMask`）・十字キー（`ToHat`）・表示名への変換です。 |
| `Controller/GameControllerProfile.cs` | `GameTitles/*.json` を読み、ゲームごとの「操作名 → ボタン」の割り当てとタイトル判定の設定を持ちます。`GameTitleCatalog` が一覧と検索を担当します。 |

### 3.2 画面（XAML）

| ファイル | 役割と主な処理 |
| --- | --- |
| `MenuWindow` | 最初のメニューです。「ゲーム」で `ProjectSelectionWindow` を開きます。ほかのボタンは未実装のメッセージを出します。 |
| `ProjectSelectionWindow` | 最近使ったプロジェクトの一覧、新規作成、ファイル参照、一覧からの削除をします。開くと `MainWindow` を作って表示します。 |
| `NewProjectWindow` | プロジェクト名とゲームタイトル（`GameControllerProfile`）を選びます。 |
| `ComPortSelectionWindow` | Pico をつなぐ COM ポートを選びます。 |
| `MainWindow` | キャプチャ映像の表示です。`DispatcherTimer`（`CaptureTimer_Tick`）でフレームを読み、画面に出します。スクリーンショット（`SaveScreenshot`）と録画（`ToggleRecording`）、別スレッドから最新フレームのコピーを取る `TryCopyLatestFrame`、一定間隔で `GameTitleDetector` を使ってプロジェクトと違うゲームが映っていないかを確かめる `CheckGameTitle` があります。 |
| `ControlWindow` | 操作パネルです。COM ポートとキャプチャデバイスの選択、接続、Manual 操作（`ToggleManualControl` で `SwitchController` を作る）、AUTO 画面と移動画面を開く、プロジェクトの保存、ログの保存をします。閉じるときに保存先のあるプロジェクトは自動で保存します。 |
| `AutoGameWindow` | 孵化メニューです。孵化するポケモン・ボックスを設定し（`LoadFromSettings` / `ApplyToSettings`）、Start で `AutomationRuntime` を作って動かし、End で止めます。状態は `DispatcherTimer` で `SharedGameState` から表示します。 |
| `EggHatching/PokemonPickerWindow` | ゲームに出るポケモンをドット絵つきで選ぶダイアログです。 |
| `EggHatching/BoxNameEditorWindow` | ボックス名の一覧を編集します。 |
| `Navigation/NavigationWindow` | 移動の画面です（4 章）。 |

### 3.3 Automation（自動孵化）

AUTO の Start で、次の 4 つのスレッドが `BlockingCollection` でつながって動きます。UI スレッドは状態の表示だけを行います。

```text
MainWindow の映像
   │ SharedFrameSource（TryCopyLatestFrame でコピーを受け取る）
   ▼
CaptureService（Capture スレッド）
   │ BlockingCollection<FramePacket>（容量制限あり。古いフレームは捨てて Dispose）
   ▼
VisionService（Vision スレッド）
   │ IVisionAnalyzer.Analyze
   │   VisionTemplates/SV があれば TemplateVisionAnalyzer、無ければ OpenCvVisionAnalyzer
   │ BlockingCollection<VisionResult>
   ▼
StateMachineService（StateMachine スレッド）
   │ HatchStateMachine.Evaluate → Apply（状態と送る操作を決める）
   │ BlockingCollection<IControllerCommand>
   ▼
ControllerService（Controller スレッド）
   │ PressButtonCommand / MoveStickCommand / WaitCommand / ReleaseAllCommand を順に実行
   ▼
SwitchController.SendAutomaticReport → Pico
```

| ファイル | 役割と主な処理 |
| --- | --- |
| `AutomationModels.cs` | `GameState`（`GetEggPower` → `StartPicnic` → `WaitEggGeneration` → `SetupParty` → `PrepareHatching` → `Hatching` → `CheckShiny` → `RefillEgg`、ほかに `Stopped` / `Completed` / `Faulted`）、操作コマンド、UI と共有する `SharedGameState` です。 |
| `VisionModels.cs` | `GameScreen`（`MainMenu`、`Box`、`Map`、`RestaurantMenu`、`Picnic`、`Unknown` など）、`VisionResult`（画面・信頼度・カーソル位置）、`FramePacket`、`IVisionAnalyzer` です。VisionCheck からも参照します。 |
| `AutomationRuntime.cs` | キューと 4 サービスを作って `Start` し、`Stop` で順に止めます。Analyzer は `TemplateVisionAnalyzer.TryLoadDefault` で読み、読めなければ `OpenCvVisionAnalyzer` を使います。 |
| `CaptureService.cs` | `IFrameSource` の実装（キャプチャデバイスを直接開く `OpenCvCaptureSource`、MainWindow の映像を共有する `SharedFrameSource`）と、フレームを読んでキューに入れるスレッドです。 |
| `VisionService.cs` | フレームを Analyzer に渡して結果をキューに入れるスレッドです。`OpenCvVisionAnalyzer` は明るさとエッジの量を測るだけで、画面は `Unknown` を返します。 |
| `HatchStateMachine.cs` | 判定結果から次の状態と送る操作を求めます（`Evaluate` は状態を変えず、`Apply` で反映）。認識できない状態が一定時間（既定 10 秒）続いたとき、または色違い候補を見つけたときは `Faulted` にして止めます。AUTO と孵化ステップ実行画面の両方から使います。 |
| `StateMachineService.cs` | 判定結果を受け取って `HatchStateMachine` を進め、操作をキューに入れるスレッドです。 |
| `ControllerService.cs` | 操作コマンドを順に実行します。終わるときは必ず全入力を離します。 |
| `Simulation.cs` | 実機なしで試すための黒い画面（`SyntheticFrameSource`）と、決まった判定結果を返す `ScriptedVisionAnalyzer` です。 |

### 3.4 Automation/Vision（画像判定）

| ファイル | 役割と主な処理 |
| --- | --- |
| `ScreenTemplateCatalog.cs` | `templates.json` を読み、画面ごとのテンプレート画像（グレースケール）を読み込みます。既定のフォルダは `VisionTemplates/SV` です。 |
| `TemplateVisionAnalyzer.cs` | `Classify` でフレームを 1280x720 にそろえ、各画面のテンプレートを決まった位置の周り（`margin`）だけで探して一致度を求めます。いちばん高く、しきい値を超えた画面を答えにします。`MainMenu` と `RestaurantMenu` では、黄色い選択バーの位置からカーソルが何番目かを求めます（`DetectCursorIndex`）。 |
| `GameTitleDetector.cs` | タイトル画面の画像と HOME メニューのアイコン（複数の大きさ）で、映っているゲームを判定します。`ScoreAll` は全タイトルの一致度を返します（デバッグ画面用）。 |

`templates.json` の項目は次のとおりです。

- `baseWidth` / `baseHeight`: 座標の基準の大きさ（1280x720）。
- `screens[].screen`: `GameScreen` の名前。
- `screens[].threshold`: この画面と判定する一致度の下限。
- `screens[].templates[]`: `file`（画像）、`x` / `y` / `width` / `height`（あるべき位置）、`margin`（探す範囲の余白）。
- `screens[].cursor`: カーソル位置を求める範囲、1 項目めの中心 Y、項目の間隔、項目数。

### 3.5 Navigation（キャラクター移動）

使い方は `AutoGameApprication/Navigation/README.md` にあります。ここでは処理の流れをまとめます。

| ファイル | 役割と主な処理 |
| --- | --- |
| `NavigationWindow.xaml(.cs)` | 目的地の登録（マップ画面のカーソルの周り 200×200 を保存）、地図作り、ルートの記録・チェックポイント、そらをとぶ・ルート再生の実行、マップ設定（縮尺そろえなど）の編集、プロジェクトへの保存をします。実行は `Run` でバックグラウンドスレッドを作り `NavigationRunner` を呼びます。 |
| `NavigationRunner.cs` | 実行の本体で、ウィンドウやスレッドには依存しません。`FlyTo`（マップを開く → 縮尺をそろえる → `MapNavigator.AlignToDestination` → 決定ボタン → 着地を待つ）、`ScanMap`（地図作り）、`PlayRoute`（ルート再生とチェックポイント確認）、`GoTo`（`FlyTo` の後に着いた後のルート）があります。`ControllerAdapter` で `IMapController` を実装し、MapNavigator にコントローラーと映像を渡します。 |
| `MapNavigator.cs` | マップ画面での操作です。位置は「地図座標 = 画面座標 + View」で持ちます。`Scan` は左上の端から右へ端まで → 少し下 → 左へ … と動かして見えたアイコンを記録し、`MapAtlas` を作ります。`AlignToDestination` は、目的地に近いアイコンから順にカーソルを合わせ、合ったときに目的地の画像と照合します（地図が無ければ画面に見えるアイコンをカーソルに近い順に確かめます）。 |
| `MapVision.cs` | 画像処理です。`MapIconTemplate`（`VisionTemplates/SV/MapIcons/*.png` を読み、大きさ違いを持つ）、`DetectIcons`（アイコン検出）、`OverlapScore`（2 枚の画面の重なり具合）、`MapMosaicBuilder`（走査した画面を貼り合わせて地図の縮小画像を作る）があります。 |
| `MapModels.cs` | `MapNavigationOptions`（しきい値・待ち時間・縮尺そろえ）、`MapDestination`（目的地の画像・地図座標・アイコン番号）、`MapAtlas`（アイコン一覧・縮小画像・九等分のブロック）、`MapIcon`、`NavigationException` です。 |
| `NavigationImages.cs` | フレームを 1280x720 のグレースケールにする、カーソルの周りを切り出す、PNG にする、チェックポイント画像を作って比べる処理です。 |
| `NavigationSettings.cs` | プロジェクトに保存する目的地・ルート・地図です。ルートは `RouteStep`（HID レポートと時間、またはチェックポイント）の並びです。 |
| `RouteRecorder.cs` | Manual 操作で送った HID レポートを時間つきで記録し、チェックポイントを挟んでルートにします。 |

そらをとぶの流れ（`NavigationRunner.FlyTo`）は次のとおりです。

```text
Y でマップを開く → マップ画面になるまで待つ
  → 縮尺そろえ（例: ZL*4, ZR）を押す
  → 地図が使えるか確認（縮尺そろえが地図を作ったときと同じか）
  → MapNavigator.AlignToDestination
       今の画面が地図のどこかを調べる（地図の縮小画像と照合）
       候補のアイコン（目的地に近い順、最大 MaxCandidates 個）ごとに
         スティックでカーソルを動かす（動いた量を測って View を更新）
         カーソルの真下にアイコンが来たら、カーソルの周りと目的地の画像を照合
         一致すれば終わり／違えば次の候補
  → 決定（既定: A → 1.2 秒待つ → A）
  → 着地して操作できるまで待つ（既定 6 秒）
```

### 3.6 Debug（Debug ビルドのみ）

| ファイル | 役割と主な処理 |
| --- | --- |
| `ControlWindow.Debug.cs` | ControlWindow に Debug メニューを足し、起動時にログ画面を開きます。 |
| `LogWindow` | `AppLog` の内容を表示します。 |
| `VisionDebugWindow` | ライブ映像か保存画像に対して、画面判定・カーソル位置・ゲームタイトル判定を実行し、一致度・しきい値・判定枠を表示します。コントローラーには何も送りません。 |
| `HatchStepDebugWindow` | 自動孵化の状態遷移を、判定だけ・1 ステップずつ・通常実行で動かします。まだ判定できない項目は画面で上書きできます。 |

### 3.7 その他

| ファイル | 役割と主な処理 |
| --- | --- |
| `EggHatching/EggHatchSettings.cs` | 孵化するポケモンとボックスの選択、ボックス名の一覧です。`Normalize` で欠けた値を補います。 |
| `PokemonData/PokemonDatabase.cs` | `pokemon_db.json` を読み、ゲームごとのポケモン一覧、名前・図鑑 No. での検索、ドット絵（exe に埋め込み、無ければダウンロード）を提供します。 |
| `EggHatch.cs` | 古い孵化処理の入口で、今は使っていません。 |

## 4. 出力フォルダ（実行時）に置かれるもの

`AutoGameApprication.csproj` で、次のものがビルド時に出力フォルダへコピーされます。

- `VisionTemplates/**`（今は `VisionTemplates/SV/...`）
- `GameTitles/*.json`、`GameTitles/images/*.png`
- `PokemonData/*.json`

ポケモンのドット絵（`Icon/ドットimage`）は exe にリソースとして埋め込みます。`Debug/` フォルダのファイルは Release ビルドでは除外されます。

## 5. VisionCheck との関係

`VisionCheck`（コンソールツール）は、次のファイルをコピーせずにリンクしてコンパイルします。アプリと同じ判定ロジックを保存画像で確かめるためです。

- `Automation/VisionModels.cs`、`Automation/Vision/*.cs`
- `Controller/*.cs`、`AppLog.cs`
- `Navigation/NavigationImages.cs`、`Navigation/Map*.cs`

これらのファイルは WPF に依存させないでください（VisionCheck は `net8.0` のコンソールアプリです）。詳しくは `VisionCheck/VisionCheck構成とフロー.md` を参照してください。
