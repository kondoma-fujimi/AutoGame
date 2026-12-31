"""「画面と操作の記録」で貯めた画像から、似すぎた画像と真っ暗な画像を除いて、正解付け用の画像を選ぶ。

例: python PickFrames.py 記録フォルダ1 記録フォルダ2 --out D:/AutoGameDataset/dondozo
"""
import argparse
import csv
from pathlib import Path

import cv2
import numpy as np


def read_image(path):
    # cv2.imread は日本語を含むパスを読めないことがある
    return cv2.imdecode(np.fromfile(path, np.uint8), cv2.IMREAD_COLOR)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sessions", nargs="+", type=Path, help="session.json がある記録フォルダ")
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--gap-ms", type=int, default=1000, help="選ぶ画像の最短の間隔")
    parser.add_argument("--min-diff", type=float, default=6.0, help="直前に選んだ画像との明るさの差の平均（0〜255）")
    args = parser.parse_args()

    images = args.out / "images"
    images.mkdir(parents=True, exist_ok=True)
    rows = []
    for session in args.sessions:
        last_time, last_small, seen, picked = None, None, 0, 0
        with open(session / "frames.csv", encoding="utf-8-sig", newline="") as f:
            for row in csv.DictReader(f):
                seen += 1
                t = int(row["t_ms"])
                if last_time is not None and t - last_time < args.gap_ms:
                    continue
                image = read_image(session / row["file"])
                if image is None:
                    continue
                gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
                if gray.std() < 8:  # 暗転・読み込み中
                    continue
                small = cv2.resize(gray, (64, 36), interpolation=cv2.INTER_AREA).astype(np.float32)
                if last_small is not None and np.abs(small - last_small).mean() < args.min_diff:
                    continue
                name = f"{session.name}_{int(row['frame']):06d}.jpg"
                (images / name).write_bytes((session / row["file"]).read_bytes())
                # group: 同じ場面の画像が学習用とテスト用に分かれないよう、この単位で分ける
                rows.append([name, f"{session.name}_{row['episode']}", session.name, row["frame"], t])
                last_time, last_small = t, small
                picked += 1
        print(f"{session.name}: {seen}枚から{picked}枚")

    with open(args.out / "images.csv", "w", encoding="utf-8-sig", newline="") as f:
        writer = csv.writer(f)
        writer.writerow(["file", "group", "session", "frame", "t_ms"])
        writer.writerows(rows)
    print(f"合計 {len(rows)}枚 / 場面 {len({r[1] for r in rows})}個 -> {args.out}")


if __name__ == "__main__":
    main()
