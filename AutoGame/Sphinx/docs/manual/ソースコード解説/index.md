# ソースコード解説

AutoGame のアプリ（`AutoGame/XAML/AutoGameApprication`、C# / WPF）のソースコードを、機能を自分で足せるように解説します。

```{note}
2027/1/2 時点の [PR 66](https://github.com/kondoma-fujimi/AutoGame/pull/66) のブランチ（`985a2bd`）をもとにしています。
PR 66 がマージされるまで、HOME から親を持ってくる処理や Discord の「/ユーザー」「/ソフト」などは main にありません。
ファイルの行番号は変わりやすいので、クラス名とメソッド名で書いています。Visual Studio の Ctrl+T で探せます。
```

```{toctree}
:maxdepth: 2

自動操作
Discord
大会のお金集め
```

大会のお金集めを作るだけなら、[大会のお金集め](大会のお金集め.md) から読み、分からない所だけ [自動操作](自動操作.md) と [Discord](Discord.md) に戻るのが近道です。

## 全体の流れ

```text
Switch ──HDMI──> キャプチャボード ──> MainWindow（ゲーム画面。最新の 1 枚を持つ）
  ^                                      │ TryCopyLatestFrame
  │                                      v
  │                          HatchStepRunner / NavigationRunner / FieldSearch
  │                            画面を見る → 判断する → ボタンを送る
  │                                      │ SendAutomaticReport
  └──USB── Pico <──シリアル── SwitchController

AutoGameWindow（AUTO 画面）が始める・止める ──> DiscordWebhookNotifier ──> Discord へ知らせ
Discord のコマンド ──> DiscordBot ──> ControlWindow ──> AutoGameWindow
```

## フォルダーの役割

| 場所 | 役割 | まず見るファイル |
| --- | --- | --- |
| 直下 | 画面（ウィンドウ）とコントローラーの送信 | `MainWindow.xaml.cs`、`ControlWindow.xaml.cs`、`AutoGameWindow.xaml.cs`、`SwitchController.cs` |
| `Automation/` | 画面判定のモデルと、工程の名前（`GameState`） | `VisionModels.cs`、`AutomationModels.cs` |
| `Automation/Vision/` | 画像から画面の種類・ボックスの中身を読む | `TemplateVisionAnalyzer.cs`、`BoxScreenVision.cs` |
| `VisionTemplates/SV/` | 画面判定の見本の画像と座標 | `templates.json` |
| `Controller/` | ボタンの定義、画面のコントローラー、スリープ防止 | `SwitchButton.cs` |
| `EggHatching/` | 自動孵化の工程、戦闘、Discord | `HatchStepRunner*.cs`、`DiscordBot.cs`、`DiscordNotifier.cs` |
| `Navigation/` | そらをとぶ、ルートの記録と再生、文字認識 | `NavigationRunner.cs`、`WindowsOcrLabelReader.cs` |
| `FieldSearch/` | フィールドの色違い探し | `FieldSearchPanel.xaml.cs`、`FieldScreen.cs` |
| `Swsh/` | ソード・シールドの AUTO 画面 | `SwshAutoWindow.xaml` |
| `BlueberryQuests/` | ブルーレクリエーションの課題の読み取り | `QuestScreen.cs` |
| `PokemonData/` | ポケモンの名前や画像のデータ | `PokemonDatabase.cs` |
| `Recording/`、`Dataset/` | 動画の録画、学習用の画像と操作の記録 | `HatchVideoDirector.cs`、`GameplayRecorder.cs` |
| `Projects/` | 設定（`GameSettings`）をプロジェクトファイルに保存する | `ProjectStore.cs` |
| `Debug/` | デバッグ画面。Debug ビルドの時だけ入る | `HatchStepDebugWindow.Steps.cs` |

アプリの外には、次のものがあります。

- `AutoGame/switch_controller/`：Pico のファームウェア（C++）。
- `AutoGame/XAML/VisionCheck/`：保存した画像で画面判定を試すツール。Switch が無くても動きます。
- `AutoGame/XAML/FieldCheck/`、`VideoCheck/`：色違い探しと録画の確認ツール。

## 画面どうしの関係

- `MainWindow`：ゲーム画面。キャプチャの映像、設定（`Settings`）、プロジェクトファイルの場所を持ちます。
- `ControlWindow`：ゲーム操作画面。`SwitchController` を持ち、AUTO 画面などを開きます。Discord の指示もここが受けます。
- `AutoGameWindow`：AUTO 画面。「卵孵化」（`HatchPanel`）と「フィールドの色違い探し」（`FieldPanel`）を切りかえます。

AUTO 画面はプロジェクトのゲームで分かれます。「Auto」を押すと `ControlWindow.ShowAutoWindow` が選びます。

| プロジェクト | 開く画面 |
| --- | --- |
| ソード・シールド | `Swsh/SwshAutoWindow`（今は骨組みだけ） |
| それ以外 | `AutoGameWindow`（スカーレット・バイオレット用） |

剣盾に機能を足す時は、`SwshAutoWindow.xaml` のメニューに `RadioButton` とパネルを足し、`ShowMode` で切りかえます。卵孵化の中身は `SwshHatchPanel` に作ります。

同じクラスが `partial` で複数のファイルに分かれています。たとえば `HatchStepRunner` は 11 個のファイルで 1 つのクラスです。`private` のメソッドが見つからない時は、`HatchStepRunner.*.cs` の別のファイルを探してください。

`Automation/` の `AutomationRuntime` や `StateMachineService` は、キューを使う前の作りです。今の AUTO は使っておらず、`HatchStepRunner` が直接動かします。新しい機能の手本にはしないでください。

## 設定を足す時

`GameSettings` にプロパティを足すと、プロジェクトファイル（JSON）に自動で保存されます。古いファイルには項目が無いので、`= new();` のように初めの値を必ず付けます。
