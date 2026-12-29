# AutoGameDebug.ps1 の使い方

アプリの画面をコマンドで操作します。起動していなければ起動し、最後に開いたプロジェクトを開きます。アプリを終了させることはありません。

## 使う前に

- アプリをビルドしておきます。`ログ出力` などの Debug メニューを使うので、Debug ビルドが必要です。
- `press` は、アプリでコントローラーに Manual でつないでいるときだけ使えます。

## コマンド

```powershell
.\AutoGameDebug.ps1 status                               # 起動中か、どの画面が開いているか
.\AutoGameDebug.ps1 open all                             # 全部の画面を開く
.\AutoGameDebug.ps1 open map                             # 地図作成の画面だけ開く
.\AutoGameDebug.ps1 shot game                            # ゲーム画面の画像を保存する
.\AutoGameDebug.ps1 log map                              # 画面のログを読む
.\AutoGameDebug.ps1 controls map                         # ボタンや入力欄の一覧
.\AutoGameDebug.ps1 click vision -Control RunOnceButton  # ボタンを押す（名前か ID）
.\AutoGameDebug.ps1 set map -Control StepMillisecondsTextBox -Value 60 -Force   # 値を入れる
.\AutoGameDebug.ps1 press -Button B -Force               # Switch のボタンを 1 回押す（A・B・X・Y）
.\AutoGameDebug.ps1 test all                             # 安全な機能を順に試し、結果をまとめる
.\AutoGameDebug.ps1 test all -Video                      # 映像が要る機能も試す
```

## 画面の名前

| 名前 | 画面 |
|---|---|
| `game` | ゲーム画面 |
| `control` | ゲーム操作 |
| `log` | ログ出力 |
| `auto` | Auto（自動孵化の設定） |
| `nav` | 移動（目的地・ルート） |
| `vision` | AI解析デバッグ |
| `map` | 地図作成（手動） |
| `hatch` | 孵化ステップ実行 |
| `recorder` | 画面と操作の記録 |

## 主なオプション

| オプション | 意味 |
|---|---|
| `-Force` | ゲーム機への送信、保存、削除などの可能性がある操作を許可する |
| `-Index 2` | 同じ名前の部品が複数あるとき、何番目かを選ぶ |
| `-Project 名前` | 起動するときに開くプロジェクトを選ぶ |
| `-ProcessId 番号` | アプリが 2 つ以上起動しているとき、どれかを選ぶ |
| `-OutputDirectory フォルダ` | 画像や結果の保存先を変える |

## 保存先と注意

- 画像と結果は `ドキュメント\AutoGame\Debug\日時` に入ります。`test` の結果は、その中の `report.md` です。
- `set` で変えた値は、アプリを閉じるときにプロジェクトへ保存されることがあります。
