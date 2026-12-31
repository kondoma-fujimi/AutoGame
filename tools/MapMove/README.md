# 地図の移動のスクリプトの使い方

「地図作成（手動）」の画面のボタンを代わりに押して、ゲームの地図のカーソルを動かします。カーソルを動かすだけで、そらをとぶの決定は押しません。

## 使う前に

1. アプリで、「Capture board」で映像に、「Pad」でコントローラーにつなぎます。
2. ゲームで地図（そらをとぶ）を開きます。
3. `.\AutoGameDebug.ps1 open map` で「地図作成（手動）」の画面を開きます。
4. `.\KeepSwitchAwake\KeepSwitchAwake.ps1 pause` でスリープ防止を止めます。終わったら `resume` で再開します。

## MapMove.ps1

```powershell
.\MapMove\MapMove.ps1 list                                    # 地点の一覧を出す（ゲームには送らない）
.\MapMove\MapMove.ps1 move -Steps "go:ベイクタウン" -Force      # 1 か所へ移動する
.\MapMove\MapMove.ps1 move -Steps "R3,U2,snap,read" -Force     # 細かく動かす
.\MapMove\MapMove.ps1 repeat -Goal ベイクタウン -Starts "ポケモンリーグ,ナッペ山ジム" -Force   # 成功率を測る
```

`-Steps` は、次のものをカンマで区切って並べます。大文字と小文字は区別します。

| 書き方 | 意味 |
|---|---|
| `go:地点名` | その地点へ移動する |
| `U2` `D2` `L2` `R2` | 上・下・左・右へ、数字の回数だけ動かす |
| `u` `d` `l` `r` | 上・下・左・右へ、長めに 1 回動かす |
| `snap` | 近くのアイコンに合わせる（画面の「◎」） |
| `read` | 地点の札を読む |

`repeat` は、`-Starts` の場所へ行ってから `-Goal` へ移動することを順に繰り返します。結果は `ドキュメント\AutoGame\Debug\repeat_日時\result.txt` に入ります。`-Force` を付けないと、地点の名前が一覧にあるかだけを確かめます。

## WatchMapTest.ps1

移動している間、ゲーム画面を 1 秒ごとに撮り、画面のログも保存します。ゲームには何も送りません。別の PowerShell で先に始めておき、90 秒以内に移動を始めます。

```powershell
.\MapMove\WatchMapTest.ps1 -Out "$HOME\Documents\AutoGame\Debug\test1"                  # 操作が 1 つ終わるまで
.\MapMove\WatchMapTest.ps1 -Out "$HOME\Documents\AutoGame\Debug\test1" -UntilStopFile   # repeat が終わるまで
```

`repeat` と一緒に使う時は、`repeat` にも同じフォルダを `-Out` で指定します。毎回、新しいフォルダを使ってください。

## 全部の地点を回るテスト

「地図作成（手動）」の画面にある「一覧の全地点へ順に移動」を使います。60 か所で約 17 分かかり、結果は `ドキュメント\AutoGame\Reports` に入ります。

## 確かめたこと

元のスクリプトは、2026年12月29日に実機の移動テストで使いました。その後、アプリを起動し直しても使えるように整理しました。整理した後に確かめたのは `list`、`-Force` なしの名前の確認、`WatchMapTest.ps1` の撮影です。`move -Force` は、`go:ベイクタウン` で 1 回移動できました（ほかの動かし方は未確認）。`repeat -Force` はまだ試していません。
