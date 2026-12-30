# 自動孵化基盤 実装内容

## 概要

設計書に基づき、Capture、Vision、StateMachine、Controllerを専用スレッドに分離し、`BlockingCollection`で接続する自動化基盤を追加しました。

```text
Capture Thread
	↓ BlockingCollection<FramePacket>
Vision Thread
	↓ BlockingCollection<VisionResult>
StateMachine Thread
	↓ BlockingCollection<IControllerCommand>
Controller Thread
	↓
SwitchController / 8バイトHIDレポート
```

UIスレッドは自動処理を実行せず、`AutoGameWindow`の状態表示だけを`DispatcherTimer`で更新します。

> AUTO（`AutoGameWindow`）の Start は、上のスレッド構成（`AutomationRuntime` / `HatchStateMachine`）ではなく、「孵化ステップ実行」と同じ `HatchStepRunner` を使います。「町へ移動する」から確認なしで工程を続けて動かし、`Completed`（タマゴが無くなった）・色違い候補（`ShinyFoundException`）・エラー・End で止まります。親・言語・孵化用ポケモン・ボックスは AUTO の画面、ルートや料理・町などは「孵化ステップ実行」で入れた設定を使います。`AutomationRuntime` は今は使っていません（`HatchStateMachine` は Debug の「状態遷移」タブで使います）。

## Capture保存先

Control画面の「Capture先変更」で保存フォルダーを選択し、「Defaultに戻す」で起動時の既定フォルダー（`Environment.CurrentDirectory`）へ戻せます。現在の保存先は画面上部に表示されます。

スクリーンショットは選択フォルダーの`image`サブフォルダーへ、録画は`video`サブフォルダーへ動画（mp4、音なし）で保存します。この保存先は`GameSettings.OutputDirectory`として設定ファイルにも保存されます。

## 動画の録画

`Recording/VideoRecorder`が、ゲーム画面の最新の画像を1秒30枚で受け取り、Windowsの機能（`WindowsVideoEncoder`）でH.264のmp4にします。1920x1080で1分約60MBです。録画に失敗しても、ログに書いて録画だけをやめます。AI学習用の「画面と操作の記録」（`Dataset/GameplayRecorder`）とは別の機能です。

- Control画面の「録画」ボタン: `video\録画_日時.mp4`
- AUTOの「動画を残す」（既定はオン）: `video\孵化_日時\`に、`HatchVideoDirector`が工程に合わせて分けて保存します。

| ファイル | 中身 |
|---|---|
| `1_準備.mp4` | 町へ移動〜孵化の準備。孵化のくり返しに入ったら終わる |
| `2_孵化ループ.mp4` | タマゴの補充〜孵化〜色違いの確認。1回（5個）ごとに上書きし、最後の1回だけが残る |
| `色違い_日時.mp4` | 色違いが見つかった回。上書きしない |
| `途中_日時.mp4` | 孵化を始めてから色違いを確かめ終わる前に止まった回 |

色違いは手持ちの5個が全部かえった後に確かめるので、時間ではなく1回ごとに上書きします。

動画の書き出しと分け方は`XAML/VideoCheck`で確かめられます。

## 追加ファイル

- `Automation/AutomationModels.cs`
  - `GameState`、`GameScreen`、`FramePacket`、`VisionResult`
  - `SharedGameState`
  - `IControllerCommand`とボタン・スティック操作コマンド
- `Automation/CaptureService.cs`
  - `IFrameSource`
  - `OpenCvCaptureSource`
  - Capture専用スレッド
- `Automation/VisionService.cs`
  - `IVisionAnalyzer`
  - `OpenCvVisionAnalyzer`
  - Vision専用スレッド
- `Automation/StateMachineService.cs`
  - 自動孵化の状態遷移と操作判断
- `Automation/ControllerService.cs`
  - Controller専用スレッド
- `Automation/AutomationRuntime.cs`
  - 4つのサービス、キュー、停止処理の統合
- `Automation/Simulation.cs`
  - `SyntheticFrameSource`
  - `ScriptedVisionAnalyzer`
- `AutomationImplementation.md`
  - 本ドキュメント

## SwitchControllerの変更

既存のManual操作は維持しています。

追加したAPIは次のとおりです。

- `SendAutomaticReport`
- `ReleaseAutomaticInputs`
- `EnterAutomaticMode`
- `ExitAutomaticMode`

自動操作でも既存と同じ8バイトのHIDレポートを使用します。送信処理にはロックを使用し、Manual用の20msタイマーが自動操作中のレポートを上書きしないようにしています。

自動操作中はManualタイマーを論理的に無効化し、停止時には必ずニュートラルレポートを送信します。

## 操作コマンド

現在のコマンドは以下です。

- `PressButtonCommand`
- `MoveStickCommand`
- `WaitCommand`
- `ReleaseAllCommand`

コマンドはControllerキューへ追加され、Controller専用スレッドが順番に実行します。ボタン押下やスティック操作の後は、`finally`で入力解除を行います。

## 状態遷移

実装した状態は以下です。

- `GatherParents`（親1・親2をボックスから探して手持ちに加える。最初の工程）
- `GetEggPower`
- `StartPicnic`
- `WaitEggGeneration`
- `SetupParty`
- `PrepareHatching`
- `Hatching`
- `CheckShiny`
- `RefillEgg`
- `Stopped`
- `Completed`
- `Faulted`

認識結果が不明な状態で操作を進めないようにしています。色違い候補を検出した場合、または認識信頼度がない状態が一定時間続いた場合は`Faulted`へ遷移して自動操作を停止します。

## 画像認識と学習モデル

`IVisionAnalyzer`を差し替えれば、学習モデルを接続できます。

```csharp
public interface IVisionAnalyzer
{
	VisionResult Analyze(FramePacket frame, CancellationToken cancellationToken);
}
```

現在の`OpenCvVisionAnalyzer`は、OpenCVで次の基礎特徴量を計算します。

- グレースケール変換
- 平均輝度
- Cannyエッジ検出
- エッジ比率
- フレーム解像度

ポケモンSVの画面状態や色違いを確定するテンプレート・学習済みモデルはまだ組み込んでいません。確信のない状態を誤ってゲーム状態と判定しないよう、現在は`Unknown`結果を返します。

将来的には、例えばONNX Runtimeを利用した実装を追加します。

```csharp
public sealed class OnnxVisionAnalyzer : IVisionAnalyzer
{
	public VisionResult Analyze(FramePacket frame, CancellationToken cancellationToken)
	{
		// ONNXモデルで推論し、VisionResultへ変換する
		throw new NotImplementedException();
	}
}
```

`AutomationRuntime`生成時に、このAnalyzerを渡せば既存のスレッド構成を変更せずに置き換えられます。

## 実機未接続時の確認

`SyntheticFrameSource`と`ScriptedVisionAnalyzer`を利用できます。

- `SyntheticFrameSource`は黒いOpenCV画像を生成します。
- `ScriptedVisionAnalyzer`は指定した`VisionResult`を順番に返します。
- 実際のキャプチャデバイスを必要としません。

Controllerを使用する統合テストでは、COMポートを開くため実機またはシリアルポートのテスト環境が必要です。画像処理と状態機械の単体テストでは、Controllerコマンドをキューから取り出して検証する構成にしてください。

## 実機接続前の確認手順

1. Picoを接続し、Manual操作でCOMポートとHIDレポート形式を確認する。
2. キャプチャデバイスをManual画面で確認する。
3. Manualコントローラーを接続する。
4. Auto画面を開く。
5. Startを押す。
6. UI側のキャプチャが停止し、Capture専用スレッドへ切り替わることを確認する。
7. Status表示とAppLogで各スレッドの状態を確認する。
8. Endを押し、ニュートラルレポートが送信されることを確認する。

## 現時点の制限事項

- ポケモンSV固有の画面テンプレートは未登録です。
- 卵数、ピクニック、ボックス、孵化、色違いの認識は、学習モデルまたはゲーム画面用Analyzerの追加が必要です。
- 状態機械の操作シーケンスは設計骨格であり、実際のゲーム画面での座標・待機時間調整が必要です。
- Auto開始時は、既存のUIキャプチャを停止して専用Captureへ切り替えます。
- Auto操作には既存Manualコントローラーの接続が必要です。
- 認識が不確かな場合は、安全のため操作を停止します。

## 安全設計

- フレームキューと認識結果キューには容量制限を設定しています。
- 古いフレームを処理できない場合は破棄し、`Mat.Dispose()`を呼び出します。
- Controller停止時には全入力解除を行います。
- ManualとAutoの同時送信を防ぎます。
- 色違い候補を検出した場合は停止します。
- スレッド終了時にキューを完了し、各リソースを破棄します。
- 自動処理中の例外はAppLogへ記録します。

## 次の実装候補

1. 実際のゲーム画面からROIを登録する。
2. 画面種別ごとのテンプレートマッチングを追加する。
3. 学習用画像を収集し、画面状態分類モデルを作成する。
4. ONNX Runtime用Analyzerを追加する。
5. 実機を使わないControllerコマンド検証用のインターフェースを追加する。
6. 各状態の操作シーケンスをゲーム画面に合わせて調整する。
7. 色違い検出時に通知音・画面表示・自動停止を追加する。

## 画面判定（テンプレートマッチング）

`Automation/Vision/TemplateVisionAnalyzer.cs` が、キャプチャ画像を 1280x720 に揃えてから、画面ごとに決まった位置のUI部品（メニュー見出しやボタン案内）をテンプレートマッチングで探し、`GameScreen` を判定します。

- テンプレート定義と画像: `VisionTemplates/SV/templates.json`（ビルド時に出力フォルダーへコピー）
- 対応している画面: `MainMenu`、`Box`、`Map`、`RestaurantMenu`、`Picnic`（いずれも SV）
- `MainMenu` と `RestaurantMenu` では、黄色い選択バーの位置からカーソルが何番目の項目にあるかを `VisionResult.CursorIndex` に入れます（0 始まり、不明なら -1）
- `AutomationRuntime` は、出力フォルダーに `VisionTemplates` があれば `TemplateVisionAnalyzer` を使い、無ければ従来の `OpenCvVisionAnalyzer` を使います
- 判定結果は Vision スレッドのログに `screen=..., confidence=..., scores=[...]` として出ます

保存画像で判定を確かめるには `../VisionCheck/README.md` のツールを使います。
`GameScreen`、`VisionResult`、`FramePacket`、`IVisionAnalyzer` は、このツールからも参照できるように `Automation/VisionModels.cs` へ移しました（名前空間は同じです）。

## キャプチャの共有

自動化の Start ではキャプチャボードを開き直しません。ゲーム画面（`MainWindow`）が表示中の映像を `SharedFrameSource` 経由で受け取ります。
キャプチャボードに未接続のときだけ、Start 時にゲーム画面側で接続します。自動化を End しても、ゲーム画面の接続はそのまま残ります。

## Debugモード（Debugビルドのみ）

`Debug/` フォルダーの画面は Debug ビルドのときだけコンパイルされます（`AutoGameApprication.csproj` で Release から除外）。
Debug ビルドではゲーム操作画面に「Debug」メニューが出て、次の画面を開けます。

- ログ出力: アプリ全体のログ（起動時に自動で開きます）。
- AI解析デバッグ（`VisionDebugWindow`）: ライブ映像か保存画像に対して、画面判定・カーソル位置・ゲームタイトル判定を好きなときに実行し、一致度・しきい値・判定枠を表示します。コントローラーには何も送らないので、Manual操作と同時に使えます。
- 孵化ステップ実行（`HatchStepDebugWindow`）: 「工程ごとの実行」と「状態遷移」の 2 つのタブがあります。
- 工程ごとの実行タブ（`HatchStepDebugWindow.Steps.cs` / `EggHatching/HatchStepRunner.cs`）
  - 左の一覧で工程を選ぶと、その工程に必要な設定（親の名前とボックス、手持ちの位置、レストランの目的地、待つ時間、タマゴのボックス、色違いマークの範囲としきい値など）を入力できます。設定は「プロジェクトに保存」でプロジェクトファイル（`EggHatch.Steps`）に保存します。
  - 「ボックス名を編集…」で、孵化メニューと同じボックス名の一覧を編集できます。
  - 「画面から読み込む」は、今ゲームで表示しているボックスから R で 1 つずつ切りかえながら 32 個のボックス名を文字認識で読み、その順で一覧にします（最初に表示していたボックスが 1 番目）。始める前に、1 番目にしたいボックスを表示するよう確認が出ます。最後に編集画面で確認・修正できます。
  - 「判定する」は今の画面で、画面の種類・メニューのカーソル・ボックスのカーソル位置・ボックス名・右上の名前（親1・親2・タマゴと一致するか）・色違いマークの値・会話の文字を表示します。ボタンは押しません。
  - 「この工程だけ」「ここから続けて」で工程の操作と判定を実行します。「1操作ずつ確認する」がオンなら、ボタンを送る前に毎回止まり、「送る」を押したときだけ送ります。
  - 工程の中身:
    0. 町へ移動する（そらをとぶ）: マップを開き、全体図でプレイヤーのアイコン（MapIcons/player.png）を探して地図画像での現在地のエリアを調べる。町のあるエリア（ベイクタウンなら map_reference.json で南6番エリア）か、設定の「ほかに近くとみなすエリア」にいれば、マップを閉じて飛ばす。違えば、または現在地が分からなければ、キャラクター移動のそらをとぶ（FlyTo）で町へ向かう。タマゴが無くなってやり直すときもここから。
    1. 親1・親2を手持ちに加える: X → ボックス → L/R でボックスを切りかえ（ボックス名を文字認識。カーソルがボックス名の欄や 1 段目にあると黄色地・三角・ポケモン名の吹き出しで文字が隠れるので、先に 2 段目へ動かしてから読む）→ ポケモンのいるマスを全部順に選び、右上の名前（ニックネームと 2 行目のポケモン名）が親の名前と一致したら Y でつかんで指定の手持ちに置き、置いた後も名前で確かめます。見本のアイコン（ボックスのマスを切り出した画像）を設定すると、似ているマスから先に確かめます。マスごとに親1・親2の両方の名前と比べ、どちらかが見つかったらその場で手持ちに加えてから、残りのマスを続けて確かめます。手持ちは、ボックスのどこにもいなかったときだけ確かめます。親は手持ちのポケモンと入れかえ（入れかわったポケモンは親がいたマスへ）、最後に親1・親2の位置（既定 1・2 番目）以外の手持ちを全部ボックスの空きマスへ預けます。手持ちは抜けると上に詰まるので、下の位置から預けます。
    2. 卵パワーを得る: （ルートがあれば）町の中を店員の前まで歩く（そらをとぶは 0. で済んでいる）→ 店員に A → レストランのメニューで右のページの料理名を読んで「フィスのコンポート」を選ぶ → 支払い・会話を A で送り、食事の画面の右上の「タマゴパワー」を確かめる → 「またのご来店を…」で終わり、（ルートがあれば）レストランと町を出る（drawio「SV_孵化手順」の手動の手順と「各画面画像_SV」の画像に合わせた）。
    3. ピクニックを始める: X → ピクニック → ピクニック画面を判定。
    4. タマゴができるのを待つ: タマゴパワーが続く 30 分の間、5 分おきにバスケットを確かめる（drawio の「卵が産まれているかをバスケットの中身で確認(5分おき)」「30分間は確認し続ける」）。 確かめるたびに、タマゴを受け取ったら「まだ 中には 何も 入っていないようだ」が出るまでバスケットを確かめ直す（受け取りは「タマゴを 引きとりますか？」→ はい）。
    5. 手持ちを整理する: 名前と特性「ほのおのからだ」が一致する孵化用のポケモン（孵化メニューの「孵化用ポケモン」で名前とボックスを選ぶ。ボックスの指定があればそのボックス、無ければ全部のボックスを R で順に。指定のボックスにいなければ「全部のボックスを探す」がオンのときだけほかのボックスも探す）をボックスから探し、手持ちの親1と入れかえる（親1は孵化用のポケモンがいたマスへ）。残りの手持ち（親2など）は同じボックスの空きマスへ預ける（空きが無ければ R で次のボックス）。孵化用のポケモンが空欄なら、これまでどおり親を戻すボックスへ戻す。
    6. 孵化の準備 / 9. タマゴの補充: （孵化の準備では先に）孵化用のポケモンが手持ちにいるか確かめ（いなければ 5. と同じく親1と入れかえて残りを預ける）、タマゴのボックスで名前が「タマゴ」のマスを探して手持ちの 2〜6 番目へ移す。特性は右の欄の「とくせい」を読み、ジャッジやポケモンの絵の表示なら＋でステータスへ切りかえる。 手持ちのタマゴを入れる位置（2〜6 番目）の空きと孵ったポケモンの位置へ、タマゴのボックスから順に（無くなれば R で次のボックス）タマゴを入れる。孵ったポケモンとは入れかえになる。手持ちを預けるときも、バスケットで手持ちに入ったタマゴは残す。
    7. 孵化: スティックで円を描いて走り、会話の文字の「おや？」「うまれた」で孵化を数える。 ピクニックの後の最初の 1 回だけ、「走り回る場所へ歩くルート」（ベイクタウンの中など）を歩く。
    8. 色違いの確認: タマゴを入れた手持ちの右上の色違いマーク（白いキラキラ）の量で判定し、候補なら止める。通常なら孵化ポケモンのボックスへ移す。 色違いなら止める。ボックスのタマゴが無くなったら、「タマゴが無くなったら最初からやり直す」がオフなら終わり、オンなら 0. からやり直す。孵ったポケモンを逃がす工程はまだ無い。
  - ボックスのカーソル位置（黄色いマス）・ポケモンのいる欄・色違いマークは `Automation/Vision/BoxScreenVision.cs` で判定します（VisionCheck の `box` コマンドで保存画像を確かめられます）。名前は Windows の文字認識（日本語）で読みます。
  - ボックス名は、文字認識が元の画像と反転した画像で読んだ行を 1 つずつ一覧と比べます。読めないときはすぐに L/R を押さず、何回か読み直します。
  - 名前の比較では、ひらがな・カタカナの形の似た文字（あ/お、シ/ツ、ソ/ン など）や濁点・小さい文字の読み違いをそろえてからもう一度比べます。ボックスの切りかえは、一度決めた向き（R か L）を変えないので、読み違いで行ったり来たりしません。
  - 親が指定のボックスにいなければ（「全部のボックスを探す」がオンのとき）、今のボックスから R で順に回ります。空のボックスともう探したボックスはすぐに次へ進みます。
  - ポケモンの画像（ドット絵）での判定は、ボックスの 3D のアイコンと形・色が違い、同じポケモンでも選択中の黄色やカーソルで大きく変わるため、使っていません（サンプル画像で、同じポケモンより別のポケモンの方が近いと出ました）。
- 状態遷移タブ: 自動孵化の状態遷移を、判定結果を見ながら動かします。AUTO はまだボックスの操作をしないので、`GatherParents` は親が手持ちにいる前提ですぐ次へ進みます。
  - 判定だけ: 状態だけ進め、ボタンは押しません。
  - ステップ実行: 「1ステップ実行」を押したときだけ、表示中の操作を送って進めます。「スキップ」は操作を送らずに進めます。
  - 通常実行: 判定のたびに操作を送って進めます（AUTOと同じ動き）。
  - まだ判定できない項目（孵化パワー、タマゴ数、孵化完了、色違い候補）は、画面上で上書きできます。
  - 操作を送るには Manual でコントローラーに接続しておく必要があります。AUTO の実行中は操作を送りません。

状態遷移のロジックは `Automation/HatchStateMachine.cs` にまとめ、AUTO（`StateMachineService`）と孵化ステップ実行の両方から使っています。

ログのファイル保存（ファイル → ログを保存...）はリリースビルドでも使えます。既定の保存先は Capture先の `log` フォルダーです。
