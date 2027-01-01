# FieldCheck（フィールドの色違い探しの確認ツール）

`AutoGameApprication/FieldSearch` の判定を、実機もアプリも使わずに、記録した画像で確かめます。

```powershell
# 画像を 1 枚ずつ調べる。色違いらしい体が見えた画像を出力フォルダーに残す
#   once_… = 1 枚だけ見えた（アプリは止まらない）、stop_… = アプリが止まる
# 最後の数字は、何枚おきに見るか
dotnet run -c Release -- scan dondozo.json 画像フォルダー 出力フォルダー 1

# 画像を映像の代わりにして、アプリと同じ見張りを動かす
dotnet run -c Release -- watch dondozo.json 画像フォルダー 出力フォルダー

# ミニマップから読んだ場所と向きを positions.csv に書く
dotnet run -c Release -- locate lake_island.png 画像フォルダー 出力フォルダー
```

```powershell
# マップの画面の画像で、テラスタルの結晶の印と目的地の旗を探す
dotnet run -c Release -- terastal ..\AutoGameApprication\VisionTemplates\SV\MapIcons マップの画像フォルダー 出力フォルダー

# フィールドの画像で、ミニマップの旗と、そのタイプの結晶の印の位置を並べる
dotnet run -c Release -- minimap ..\AutoGameApprication\VisionTemplates\SV\MapIcons 画像フォルダー electric

# ミニマップのずれから数えた動いた量を、地図で読んだ場所と比べる
dotnet run -c Release -- odometer lake_island.png 画像フォルダー 出力フォルダー

# 作り物のフィールドで、旗の所まで着けるかを 16 回試す（--walls で崖を置く）
dotnet run -c Release -- travel ..\AutoGameApprication\VisionTemplates\SV\map_clickable.png 16 --walls
dotnet run -c Release -- travel ..\AutoGameApprication\VisionTemplates\SV\map_clickable.png 16 --fly
```

画像は 1 秒 5 枚で記録したもの（`tools/FieldDataset`）を使うと、アプリで見る間隔と同じになる。

```powershell
# 記録（フォルダー 1 つ、またはその親）から戦闘を探し、相手の名前、ぶつかる直前の画像の番号、色違いかを battles.csv に書く
dotnet run -c Release -- battles ..\AutoGameApprication\PokemonData\pokemon_db.json 記録フォルダー 出力フォルダー

# ブルーレクリエーションの課題の文を読み分けられるかを確かめる
dotnet run -c Release -- quests ..\AutoGameApprication\PokemonData\pokemon_db.json
```

`battles.csv` の `color` は、戦闘の始まりの黄色い星の演出で決める（`shiny`・`normal`、始まりが写っていなければ `unknown`）。1 秒 1 枚の記録では、演出を見落とすことがある。
