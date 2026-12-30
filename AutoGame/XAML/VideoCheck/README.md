# VideoCheck（動画の録画の確認ツール）

`AutoGameApprication/Recording` を、実機もアプリも使わずに確かめます。作った映像を使うので、キャプチャボードは開きません。

```powershell
# 自動孵化の工程に合わせた動画の分け方・上書き・残し方
dotnet run -- logic

# 書き出しに失敗した時、録画を止める前に理由が届くか
dotnet run -- fail

# mp4 を 5 秒書き出し、読み直して長さ・大きさ・色・向きを確かめる。CPU の使用量も出す（Windows だけ）
dotnet run -- encode video_check.mp4 5

# エンコーダーへ渡す画像（NV12、1920x1080）をそのまま書き出す
dotnet run -- raw frames.nv12 3
```
