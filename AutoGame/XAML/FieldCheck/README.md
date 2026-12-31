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

画像は 1 秒 5 枚で記録したもの（`tools/FieldDataset`）を使うと、アプリで見る間隔と同じになる。
