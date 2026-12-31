"""記録した映像から、1 時間に何匹のポケモンを見られたかを数える。

使い方: python CountSeen.py <記録フォルダ> <FieldCheck の scan が出した detections.csv>
同じポケモンを何度も数えないよう、1 場面（ピクニックで入れ替わるまで）ごとに、同時に見えた最大の数を足す。
向きを変えて別のポケモンが見えた分は数えられないので、少なめの数になる。1 枚だけの見まちがいは数えない。
"""
import argparse, collections, csv, os


def main():
    a = argparse.ArgumentParser()
    a.add_argument("record"); a.add_argument("detections")
    a.add_argument("--odds", type=float, nargs="*", default=[1365, 683], help="色違いの確率の分母")
    a = a.parse_args()
    rows = list(csv.DictReader(open(os.path.join(a.record, "frames.csv"), encoding="utf-8-sig")))
    seen = collections.Counter(r["file"] for r in csv.DictReader(open(a.detections, encoding="utf-8-sig")))
    scenes = collections.defaultdict(list)
    for r in rows:
        scenes[int(r["episode"])].append((int(r["t_ms"]), seen[os.path.basename(r["file"])]))
    total = hit = 0; used = 0.0
    for scene in scenes.values():
        counts = [c for _, c in scene]
        most = max((min(x, y) for x, y in zip(counts, counts[1:])), default=0)   # 2 枚続けて見えた数だけ
        total += most; hit += most > 0
        used += (scene[-1][0] - scene[0][0]) / 3600000
    print(f"場面 {len(scenes)}（うち見えた場面 {hit}）、{used:.2f} 時間で {total} 匹 → 1 時間に約 {total / used:.0f} 匹")
    for odds in a.odds:
        if total:
            print(f"  色違いが 1/{odds:.0f} なら、平均で約 {odds / (total / used):.0f} 時間に 1 匹")


if __name__ == "__main__":
    main()
