# VisionCheck の構成と処理フロー

`AutoGame/XAML/VisionCheck` は、保存したスクリーンショットを使って、AutoGameApprication の画面判定やマップ移動（そらをとぶ）が正しく動くかを確かめるコンソールツール（.NET 8, `net8.0`）です。
Switch やキャプチャボードをつながなくても、アプリと同じ判定ロジックを動かせます。
この資料は、2026/12/19 時点（`samples/SV` へのフォルダ整理後）のソースをもとにまとめています。

## 1. フォルダ構成

```text
VisionCheck/
├─ VisionCheck.csproj      プロジェクト（アプリのソースをリンクしてコンパイル）
├─ Program.cs              コマンドの入口（eval / classify / crop / simulate）
├─ MapSimulation.cs        作り物のマップで地図作り・カーソル合わせを試すシミュレーター
├─ README.md               使い方
│
├─ samples/                画面判定の正解つきサンプル画像
│   └─ SV/                 スカーレット・バイオレット用
│       ├─ Box/            ボックス画面（sv_box_judge.jpg, sv_box_party.jpg）
│       ├─ MainMenu/       メインメニュー（sv_menu.cursor2.jpg など）
│       ├─ Map/            マップ画面（sv_map_bake1.jpg など。simulate でも使う）
│       ├─ Picnic/         ピクニック
│       ├─ RestaurantMenu/ レストランのメニュー（.cursor0 など）
│       └─ Unknown/        どの画面にも当てはまらない画像（会話、タイトル画面など）
│
└─ samples_swsh/           ソード・シールド用（PR 14 で追加）
    ├─ Box/ MainMenu/ Map/
```

### フォルダ整理（2026/12/19）について

- `samples` 直下にあった SV 用の画面名フォルダを `samples/SV/` に移しました。
- `Program.cs` の既定値も合わせて変えています。
  - テンプレートフォルダの既定値: `../AutoGameApprication/VisionTemplates/SV`
  - `simulate` が使うマップ画像: `samples/SV/Map`
- `samples_swsh`（PR 14）は、作成者と相談してから `samples/SWSH` に統合する予定です。今は次のように、テンプレートフォルダを指定して使います。

```powershell
dotnet run -- eval samples_swsh ../AutoGameApprication/VisionTemplates_swsh
```

## 2. アプリのソースの共有

`VisionCheck.csproj` は、AutoGameApprication の次のファイルをコピーせず `<Compile Include=... Link=...>` でリンクします。アプリとまったく同じコードで判定するためです。

| リンクするファイル | 使う目的 |
| --- | --- |
| `Automation/VisionModels.cs` | `GameScreen`、`VisionResult`、`FramePacket` |
| `Automation/Vision/*.cs` | 画面判定（`TemplateVisionAnalyzer`、`ScreenTemplateCatalog`）、タイトル判定 |
| `Controller/*.cs`、`AppLog.cs` | `GameTitleDetector` が使うゲームタイトル設定とログ |
| `Navigation/NavigationImages.cs`、`Navigation/Map*.cs` | そらをとぶアイコンの検出・地図作り・カーソル合わせ（`MapNavigator`、`MapVision`、`MapModels`） |

このため、リンクしているファイルに WPF の機能を使うと VisionCheck のビルドが通らなくなります。また、VisionCheck は `ImplicitUsings` で `System.IO` が自動で入りますが、WPF のアプリ側では入らないことがあるので、`Directory` や `Path` を使うファイルには `using System.IO;` を書いてください（PR 15 で直したビルドエラーの原因です）。

## 3. コマンド

`VisionCheck` フォルダで実行します。

```powershell
dotnet run -- eval samples/SV
dotnet run -- classify path\to\screenshot.png
dotnet run -- crop path\to\screenshot.png 885 115 150 38 ..\AutoGameApprication\VisionTemplates\SV\mainmenu_header.png
dotnet run -- simulate 2 0.9
```

| コマンド | 処理 | 終了コード |
| --- | --- | --- |
| `eval <サンプルフォルダ> [テンプレートフォルダ]` | サンプルフォルダ直下の「画面名フォルダ」の画像をすべて判定し、フォルダ名（正解）と比べます。ファイル名に `.cursor2` のように書いてあれば、カーソル位置も比べます。 | 全部正解なら 0、ひとつでも違えば 3 |
| `classify <画像またはフォルダ> [テンプレートフォルダ]` | 画像を判定して、各画面の一致度を表示します。 | 0 |
| `crop <画像> <x> <y> <幅> <高さ> <出力.png>` | 画像を 1280x720 にそろえてから指定範囲を切り出し、グレースケールのテンプレート画像として保存します。`templates.json` に書く例も表示します。 | 0 |
| `simulate [seed] [速さ px/ms]` | 作り物のマップで、そらをとぶアイコンの地図作りと目的地へのカーソル合わせを試します（既定: seed 1、速さ 0.6）。 | すべて OK なら 0、NG があれば 3 |

引数が足りないときは使い方を表示して 1、例外が出たときはエラーを表示して 2 を返します。

## 4. 各ファイルの処理

### 4.1 Program.cs

トップレベルステートメントで、`args[0]` によって処理を振り分けます。

```text
args[0]
 ├─ "eval"     → Evaluate(samples, templates)
 │                TemplateVisionAnalyzer.Load(templates)
 │                画面名フォルダごとに（Enum.TryParse で GameScreen にならない名前はスキップ）
 │                  画像ごとに Classify → 画面とカーソル位置を正解と比べて OK / NG を表示
 │                「結果: n/m 枚が正解」
 ├─ "classify" → ClassifyPath(path, templates)  各画像の Classify 結果を表示
 ├─ "crop"     → Crop(...)  1280x720 にそろえて切り出し → PNG 保存 → templates.json の例を表示
 ├─ "simulate" → MapSimulationRunner.Run("samples/SV/Map", 既定テンプレート, seed, 速さ)
 └─ それ以外    → 使い方を表示
```

### 4.2 MapSimulation.cs

| クラス | 役割 |
| --- | --- |
| `MapSimulation` | `IMapController` を実装したシミュレーターです。大きな作り物のマップ（色のむら・等高線・道・点の模様、右下の一部は模様の少ない海）に、`samples/SV/Map/sv_map_bake1.jpg` から切り出したそらをとぶアイコンを置きます。SV のマップ画面のように「カーソルは画面中央、スティックでマップが動く」画面を `Render` で作ります。スティックの速さは倒し始めが遅く、毎回少しぶれます。時間は仮想時計で進むので、実時間ではすぐ終わります。 |
| `MapSimulationRunner` | シミュレーションの手順と採点です（下の流れ）。 |
| `RectCopyExtensions` | マップの絵の一部を画面に写す補助です。 |

`MapSimulationRunner.Run` の流れは次のとおりです。

```text
1. 準備
   VisionTemplates/SV/MapIcons の見本を読む（MapIconTemplate.LoadFrom）
   seed からマップとアイコンの位置を作る
2. 地図を作る
   MapNavigator.Scan で走査 → MapAtlas
   本当のアイコンの位置と比べて「見つけた数 / 誤検出 / 位置のずれ」を出す
   地図の確認画像を %TEMP%\map_atlas_sim_<seed>.png に保存
3. 地図ありの移動（5 回）
   アイコンを目的地として登録 → 離れた場所から AlignToDestination
   紐付けたアイコンが正しいか、カーソルのずれ、かかった時間（仮想）を出す
4. 地図なしの移動（5 回）
   目的地が画面内にある状態で、画面に見えるアイコンから探して合わせる
5. 結果
   どれかが NG なら「結果: NG（n 項目）」、すべて OK なら「結果: OK」
```

## 5. 確認結果の記録（2026/12/19）

フォルダ整理の後に、次のとおり確かめました。

| 確認 | 結果 |
| --- | --- |
| `eval samples/SV` | 20/20 枚が正解 |
| `eval samples_swsh ../AutoGameApprication/VisionTemplates_swsh` | 8/8 枚が正解 |
| `simulate 2 0.9` | 地図ありの移動 5/5、地図なしの移動 5/5、結果 OK |
| `simulate 1 0.6` | アイコン 21/22 を検出（誤検出 2）、地図ありの移動 4/5、地図なしの移動 5/5、結果 NG（2 項目） |

seed 1 の NG は、右下の模様の少ない海でマップの動いた量を測れず、位置がずれるためです（`Navigation/README.md` に書かれている既知の制限と同じ内容です）。フォルダ整理の前後で結果は変わっていません。

## 6. 画面を追加するとき

1. その画面で必ず同じ位置に出る部品（見出し、ボタン案内など）を選びます。背景やポケモンが映り込む場所は避けます。
2. `crop` でテンプレート画像を `AutoGameApprication/VisionTemplates/SV/` に切り出します。
3. `AutoGameApprication/VisionTemplates/SV/templates.json` に画面とテンプレートを追加します。
4. `samples/SV/<画面名>/` にその画面の画像を何枚か置き、`eval samples/SV` で全部 OK になることを確かめます。
