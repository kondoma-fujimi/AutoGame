# スクリプトの一覧

起動中のアプリ（AutoGameApprication）を、マウスを使わずに外から操作するスクリプトです。PowerShell で実行します。

| やりたいこと | スクリプト | 使い方 |
|---|---|---|
| アプリの起動、各画面を開く、ボタンを押す、画像を撮る、機能をまとめて確認する | `AutoGameDebug.ps1` | [AutoGameDebug.md](AutoGameDebug.md) |
| Switch がスリープしないよう 10 分ごとにスティックを動かす | `KeepSwitchAwake/KeepSwitchAwake.ps1` | [KeepSwitchAwake/README.md](KeepSwitchAwake/README.md) |
| 地図のカーソルを動かす、移動の成功率を測る、テスト中の画面を記録する | `MapMove/MapMove.ps1`、`MapMove/WatchMapTest.ps1` | [MapMove/README.md](MapMove/README.md) |
| スティックを倒して主人公を歩かせる、画面の向きを変える | `MoveStick/MoveStick.ps1` | [MoveStick/README.md](MoveStick/README.md) |
| フィールドのポケモンを見つける AI を作る（画像集め、学習、採点、アプリ用の変換） | `FieldDataset/` | [FieldDataset/README.md](FieldDataset/README.md) |
| 記録した画像を調べる（調査のときに使ったもの） | `MapMove/analysis/` | [MapMove/analysis/README.md](MapMove/analysis/README.md) |

## 共通の決まり

- 資料のコマンドは、この `tools` フォルダで PowerShell を開いて実行します。
- 「スクリプトの実行が無効」と出るときは、`.\名前.ps1` を `powershell -NoProfile -ExecutionPolicy Bypass -File .\名前.ps1` に置き換えます。
- ゲーム機へ送る操作には `-Force` が要ります。付けなければ送りません（スリープ防止だけは、送るためのものなので不要です）。
- アプリやゲームを操作する前にスリープ防止を `pause` で止め、終わったら `resume` で再開します。
- `KeepSwitchAwake.ps1` は `AutoGameDebug.ps1` の中の関数を使うので、`AutoGameDebug.ps1` を動かしたり名前を変えたりしないでください。

## 入れていないもの

- アプリのソースを書き換えるために 1 回だけ使ったもの。結果はソースに入っています。
- 地点 6 か所の座標を直すために 1 回だけ使ったもの。もう一度使うと座標を上書きするので外しました。
