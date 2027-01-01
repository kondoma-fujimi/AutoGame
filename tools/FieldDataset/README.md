# フィールドのポケモンを見つけるAI用の画像集め

最初の対象はオージャの湖のヘイラッシャ。別のポケモンも同じ手順で足せる。

## 1. 記録する

ゲーム機を使うので、ほかの作業が Switch を使っていないことを確かめ、スリープ防止を `pause` にしてから始める。

1. Debug → 「画面と操作の記録（AI学習用）」を開く。
2. 作業は「フィールド移動・ポケモン探し」、サイズは **1280×720**（初期設定の 640×360 では遠くのポケモンがつぶれる）、枚数は 5枚/秒。
3. 記録開始。画面の向きをゆっくり変えながら、近い・中くらい・遠い距離で映す。
4. ピクニックを開いて閉じ、ポケモンが入れ替わったら「区切るだけ」を押す。3 と 4 を繰り返す。
5. 記録停止。

区切りは、学習用とテスト用の画像を場面ごとに分けるために使う。同じ場面を両方に入れると、成績が実際より良く見える。

## 2. 集める画像の目安（最初の1回分）

| 内容 | 枚数 |
|---|---|
| ヘイラッシャが映っている | 300 |
| 映っていない（水面、岩、ほかのポケモンだけ） | 100 |

- 昼・夕方・夜、晴れ・雨を混ぜる。区切りは 30 個以上。
- 映っていない画像には、見まちがえそうな青いポケモンや、水しぶきを入れる。
- 野生の色違いは撮れる見込みが小さい。通常の色だけで学習すると見落とすおそれがあるので、色を変えた画像を学習に足し、本物の色違いで確かめられるまでは未確認として扱う。

## 3. 画像を選ぶ

```
python PickFrames.py 記録フォルダ1 記録フォルダ2 --out 保存先
```

間隔が 1 秒未満、直前とほぼ同じ、真っ暗な画像を除いて `保存先/images` に写し、`images.csv` に場面（group）を書く。元の記録は変えない。Python に `opencv-python` と `numpy` が要る。

## 4. ヘイラッシャの画像を自動で集める

`CollectFrames.ps1 -Rounds N [-Shore] -Force`。「湖の小島」へ飛び、ピクニックを開いて閉じ、岸で向きを変えながら映すのを N 回くり返す（1 回約 65 秒）。`-Shore` を付けると下の波打ちぎわから低い目線で見る（始める時も波打ちぎわに立たせておく）。記録の開始と停止は手で行う。戦闘になったら「にげる」を選ぶが、着いた直後の戦闘での動きは未確認。

## 5. 枠を付けて、学習用の一式を作る

```
python BuildDataset.py 記録フォルダ labels.json 出力フォルダ --name dondozo
```

- `labels.json` は `{"フレーム番号": [場面番号, [[x1,y1,x2,y2], ...]]}`。枠が空なら「いない画面」。
- 枠は見えている体・ひれ・尾を囲む。ひげは入れない。一部が隠れている時は、見えている部分だけ囲む。
- 出力は `train`・`valid`・`test`（場面ごとに分ける。COCO 形式。`test` は最後の採点だけに使う）と、番号付きの確認用一覧 `check/check_*.jpg`、全画面に枠を描いた `check/full`。
- 直す時は `check/index.csv` で番号からフレームを引き、`labels.json` を直して作り直す。

`--recolor` を付けると、体の色を、色違いの配色（明るい青→黄色、濃い青→白）に塗り替えた画像も足す（採点用の分は `test_recolor` に分ける）。本物の色違いの画像ではない。

`labels.json` の値の 3 つ目に `"train"` などと書くと、場面の分け方によらずその組に入る（見まちがいを直す画像を足す時に使う）。

## 6. 学習して採点する

環境は `D:/AutoGameAI/venv`（Python 3.11.9、torch 2.14.1+cu126、rfdetr 1.14.3。全部の版は `D:/AutoGameAI/requirements.lock.txt`）。Anaconda の Python から作ると、古い Visual C++ 部品が先に読まれて torch が起動しない。

```
D:/AutoGameAI/venv/Scripts/python.exe TrainDetector.py データのフォルダ 出力フォルダ --epochs 30
D:/AutoGameAI/venv/Scripts/python.exe EvalDetector.py データのフォルダ 出力フォルダ/checkpoint_best_total.pth 採点結果のフォルダ [--split test_recolor]
```

RF-DETR は Nano〜Large だけを使う（Apache 2.0）。Atto・Femto・Pico・XL・2XL は別の利用条件（PML 1.0）。

## 7. アプリで使える形にする

```
D:/AutoGameAI/venv/Scripts/python.exe ExportDetector.py 出力フォルダ/checkpoint_best_total.pth 置き場 --name dondozo --label ヘイラッシャ --data データのフォルダ
```

`dondozo.onnx` と `dondozo.json` ができる。両方をドキュメントの `AutoGame/FieldModels` に置く。`--data` を付けると、変換の前と後で結果が同じかも表示する。ポケモンを足す時は、`ExportDetector.py` の `COLORS` に色違いの体の色を足す。

## 8. 1時間に何匹見られるかを数える

FieldCheck の `scan` を記録した画像の全部にかけ、できた `detections.csv` を渡す。

```
python CountSeen.py 記録フォルダ detections.csv
```

1 場面で同時に見えた最大の数を足すので、少なめの数になる。12/31 未明の記録（湖の小島、飛び直しながら約 2 時間）では 1 時間に約 56 匹だった。

## 9. 戦闘の名前を使って、種類の正解を自動で付ける

画面と操作の記録（1 秒 5 枚）に写っている戦闘から、相手の名前を読み、ぶつかる直前の姿を切り抜いて貯める。人が枠を描かなくてよい。

```
FieldCheck battles ..\AutoGameApprication\PokemonData\pokemon_db.json 記録の親フォルダ 出力A
D:/AutoGameAI/venv/Scripts/python.exe LabelBattles.py 記録の親フォルダ 出力B 出力A/battles.csv
```

- 場所は、追加の学習をしていない RF-DETR（COCO）で見つける。知らないポケモンも「鳥」などとして見つかる。種類の名前は戦闘画面の文字だけで決める。
- 名前があいまいな時、似た候補がほかにもいる時は使わない。`check.jpg` を見て、まちがいを消してから学習に使う。
- 2027/1/1 の確認: 戦闘 70 回のうち 47 回に付き、歩いている時の 21 回は目で見てすべて合っていた。ライドポケモンで水に入っている時は、ライドポケモンを囲むまちがいが混ざる。
- 同じ戦闘の切り抜きを、学習用と採点用に分けて入れない（`labels.csv` の `battle` で分ける）。
