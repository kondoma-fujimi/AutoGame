# VisionCheck（画面判定の確認ツール）

保存したスクリーンショットを使って、自動化アプリの画面判定（`TemplateVisionAnalyzer`）が正しく動くかを確かめるコンソールツールです。
判定ロジックは `AutoGameApprication/Automation/Vision/` のファイルをそのまま参照しているので、アプリと同じ結果になります。

## 実行方法

`VisionCheck` フォルダーで実行します（.NET 8 SDK が必要）。

```powershell
# サンプル画像で判定の正解率を確認する
dotnet run -- eval samples/SV

# 画像（またはフォルダー内の全画像）を判定して、各画面の一致度を表示する
dotnet run -- classify path\to\screenshot.png

# 新しいテンプレート画像を切り出す（座標は 1280x720 に合わせた画像上の値）
dotnet run -- crop path\to\screenshot.png 885 115 150 38 ..\AutoGameApprication\VisionTemplates\SV\mainmenu_header.png

# そらをとぶアイコンの地図作りと、目的地へのカーソル合わせをシミュレーションで確かめる（seed と速さ px/ms は省略可）
dotnet run -- simulate 2 0.9
```

テンプレートフォルダーは既定で `../AutoGameApprication/VisionTemplates/SV` を使います。別のフォルダーを使うときはコマンドの最後に指定します。

## サンプル画像の置き方

`samples/<ゲーム>/<画面名>/` に画像を置きます（スカーレット・バイオレットは `samples/SV`）。画面名は `GameScreen` の値（`MainMenu`, `Box`, `Map`, `RestaurantMenu`, `Picnic`, `Unknown` など）です。
どの画面にも当てはまらないはずの画像は `Unknown` に置きます。

ファイル名に `.cursor2` のように入れると、メニューのカーソル位置（0 始まり）も確認します。例: `sv_menu.cursor2.jpg`

今入っているサンプルは draw.io の「ページ7」と「ゲームタイトルの解析」のスクリーンショットです。
実機のキャプチャ画像（アプリの「スクリーンショット」で保存したもの）を追加していくと、判定の確認がより確実になります。

## 画面を追加する手順

1. その画面でだけ必ず同じ位置に表示される部品（見出し、ボタン案内など）を選ぶ。背景やポケモンが映り込む場所は避ける。
2. `crop` コマンドでテンプレート画像を切り出す。
3. `AutoGameApprication/VisionTemplates/SV/templates.json` に画面とテンプレートを追加する（`crop` が追加例を表示します）。
4. `samples/SV/<画面名>/` にその画面の画像を何枚か置き、`eval` で全部 OK になることを確認する。
