# KeepSwitchAwake.ps1 の使い方

Switch がスリープしないように、10 分ごとに左スティックを右へ 50ms、左へ 50ms 動かします。

## 使う前に

アプリを起動し、コントローラーに「Pad」でつないでおきます。このスクリプトは、起動や接続はしません。

## コマンド

```powershell
.\KeepSwitchAwake\KeepSwitchAwake.ps1 run      # 始める（ずっと繰り返す。開いた PowerShell は閉じない）
.\KeepSwitchAwake\KeepSwitchAwake.ps1 pause    # 一時停止する（ゲームやアプリを操作する前に）
.\KeepSwitchAwake\KeepSwitchAwake.ps1 resume   # 再開する（10 分を数え直す）
.\KeepSwitchAwake\KeepSwitchAwake.ps1 status   # 動いているかと、最近の記録を見る
.\KeepSwitchAwake\KeepSwitchAwake.ps1 stop     # 終わらせる
.\KeepSwitchAwake\KeepSwitchAwake.ps1 once     # 今すぐ 1 回だけ動かす
```

`run` のほかは、別の PowerShell から実行します。間隔を変えるときは `run -Minutes 5` のように指定します。

## 動き方

- アプリからゲームを操作した時は、最後の操作から 10 分待ちます。
- 動かす時に、ゲーム画面を一瞬だけ前面に出し、すぐ元の画面に戻します。PC のキーボードやマウスを使っている間は、手が 5 秒止まるまで待ちます（2 分まで）。
- ほかの窓が前に残っていてゲーム画面を前面に出せない時や、PC を使い続けている時は、「移動」の画面でルート「スリープ防止」を再生して動かします。前面に出さなくても動きます。記録には、どちらで動かしたかが（キー）（ルート）と残ります。
- そのため、開いているプロジェクトにルート「スリープ防止」（左スティックを右 50ms、100ms 待つ、左 50ms、100ms 待つ）が要ります。`SV` には入っています。無いプロジェクトでは、ゲーム画面を前面に出せない時に動きません。
- アプリを 2 つ動かしている時は、`-AppId 番号` で使う方のプロセス番号（PID）を指定します。
- `pause` は 60 分たつと自動で切れます。長い作業では、もう一度 `pause` を実行します。
- 動かせなかった時は 1 分ごとにやり直し、続けて 10 回できなければ終わります。

## 止まった時

`status` で「動いていない」と出たら、アプリの起動とコントローラーの接続を確かめてから `run` を実行します。PC を再起動した後や、Claude に始めてもらった場合に Claude のアプリを終了した後は止まっています。

## PC を再起動した後

1. いつものアプリを起動し、プロジェクト `SV` を開きます。
2. 「ゲーム操作」の画面で「Capture board」と「Pad」を押します。
3. `tools` フォルダで PowerShell を開き、次を実行します。この PowerShell は閉じないでください。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\KeepSwitchAwake\KeepSwitchAwake.ps1 run
```

記録は `ドキュメント\AutoGame\KeepAwake\log.txt` に残ります。
