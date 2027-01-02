# Discord

Discord とのやり取りは 2 つに分かれています。片方だけでも使えます。

| | 知らせを送る | 指示を受ける |
| --- | --- | --- |
| 仕組み | Webhook（URL へ送るだけ） | Bot（つなぎっぱなし） |
| クラス | `DiscordWebhookNotifier` | `DiscordBot` |
| ファイル | `EggHatching/DiscordNotifier.cs` | `EggHatching/DiscordBot.cs` |
| 例 | 色違いが出た、止まった | `/状態`、`/停止`、`/開始` |

## 設定と秘密の値

`NotificationSettings` が、AUTO の「通知…」で入れた内容を `%LOCALAPPDATA%\AutoGame\notification.json` に保存します。プロジェクトファイルとは別なので、リポジトリーには入りません。Webhook の URL と Bot のトークンは Windows の機能で暗号化しています。

- URL・トークン・ユーザー ID は、**ログにもコードにも書かない**でください。URL を知っている人はだれでも送れ、トークンがあれば Bot を乗っ取れます。
- 通信のエラーは、`exception.Message` ではなく `exception.GetType().Name` だけをログに出します。中身に URL が入ることがあるためです。

## 知らせを送る

### 自動孵化の知らせの流れ

```text
AutoGameWindow / HatchStepRunner
 └ HatchStatusReporter.Write(new HatchStatus(...))
    ├ ドキュメント\AutoGame\Status にファイルで残す
    └ Notifiers の全員に Notify
       └ DiscordWebhookNotifier.Notify
          ├ ShouldSend   通知の設定を見て、送るか決める
          ├ Describe     文を作る
          └ SendAsync    画像を付けて送る
```

`HatchStatus` の `State`（`running`、`stopped`、`completed`、`warning`、`retrying`、`progress` など）と `Kind`（`shiny`、`missing` など）の組み合わせで、題と送るかどうかが決まります。種類を足す時は `ShouldSend` と `Describe` の両方に足します。`ShouldSend` に無い `State` は送られません。

### 孵化以外の知らせ

`HatchStatus` の文には「孵した数」が必ず入ります。孵化以外の機能では使わず、`NotifyFieldSearch` のように専用のメソッドを作ります。

`SendAsync` は `await` しますが、呼ぶ側は `_ = Task.Run(...)` で待たずに進みます。Discord が落ちていても自動操作を止めないためです。`allowed_mentions` で知らせる相手を本人だけにしているので、`BuildPayload` を通さずに送らないでください。

## 指示を受ける

### コマンドが届くまで

```text
Discord で「/停止」
 └ DiscordBot.RunCommandAsync
    ├ 送った人が本人か（_ownerId）を確かめる
    ├ DeferAsync           「考え中」を出す（3 秒以内に返事が要るため）
    ├ ExecuteAsync         コマンドの名前で分ける
    │  └ IDiscordCommandHandler.StopAsync
    │     └ ControlWindow.Discord.cs   Dispatcher で画面のスレッドへ移す
    │        └ AutoGameWindow.StopFromDiscord   実際に止めて、返事の文を返す
    └ FollowupAsync        返事を送る
```

| 場所 | 役割 |
| --- | --- |
| `DiscordBot.cs` | Discord の部品を使うのはここだけ。ゲームのことは知らない |
| `IDiscordCommandHandler` | 「何ができるか」の約束 |
| `ControlWindow.Discord.cs` | 画面のスレッドへ移して、AUTO 画面に渡す |
| `AutoGameWindow.Discord.cs` | `/状態`、`/停止`、`/次` の中身 |
| `AutoGameWindow.Switch.cs` | `/開始` の中身。孵化と色違い探しの切りかえ |

`RunCommandAsync` は裏のスレッドで動きます。`Dispatcher.InvokeAsync` を通さずに画面の部品を触ると例外になります。

### 今あるコマンド

| コマンド | 呼ばれるメソッド |
| --- | --- |
| `/状態` | `DescribeForDiscord` |
| `/停止` | `StopFromDiscord` |
| `/開始 孵化`、`/開始 色違い探し` | `SwitchFromDiscord` |
| `/開始 予約` | `StartReservedFromDiscord` |
| `/次` | `SetNextFromDiscord` |
| `/ユーザー`、`/ソフト` | `ConsoleUserSettings` |

### コマンドを足す手順

1. `DiscordBot.cs` の定数に名前を足す。
2. `BuildCommands` に、名前・説明・選べる項目を足す。登録はつながった時に自動で行われます。
3. `IDiscordCommandHandler` にメソッドを足す。
4. `ExecuteAsync` の `switch` で、そのメソッドを呼ぶ。
5. `ControlWindow.Discord.cs` に中身を書き、`AutoGameWindow` を呼ぶ。

気をつけることは 3 つです。

- **`switch` は上から順に見ます。** `/開始` のサブコマンドを足す時は、条件の無い `StartCommand =>` より上に書きます。下に書くと、自動孵化が始まってしまいます。
- **数字の項目は `long` で届きます。** `ExecuteAsync` の中の `Option(...)` は文字だけを取り出すので、数字に使うといつも `null` になります。
- 説明の文は 100 文字まで、選択肢は 25 個までです。超えると登録に失敗し、ログに「コマンドを登録できませんでした」と出ます。

### 始める前に確かめること

`SwitchFromDiscord` は、離れた所から始めても困らないように、次を確かめています。新しいコマンドでも同じにします。

- ほかの自動操作が動いていないか（`IsRunning`、`FieldPanel.IsRunning`、`controllerBusy`）。
- 止まったまま、人の確認を待っていないか（`_attention`）。色違いが画面に出ている時に動かすと、失うおそれがあります。
