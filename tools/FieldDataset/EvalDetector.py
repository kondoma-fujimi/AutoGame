"""学習した検出器を、学習に使っていない画面で採点する。見落としと見まちがいの画像も出す。

使い方: python EvalDetector.py <データのフォルダ> <重み.pth> <出力フォルダ>
しきい値は valid で決め、test では決めたしきい値をそのまま使う。
"""
import argparse, json, os, time

os.environ.setdefault("RF_HOME", "D:/AutoGameAI/models")
import cv2
import numpy as np


def iou(a, b):
    w = min(a[2], b[2]) - max(a[0], b[0]); h = min(a[3], b[3]) - max(a[1], b[1])
    if w <= 0 or h <= 0:
        return 0.0
    return w * h / ((a[2] - a[0]) * (a[3] - a[1]) + (b[2] - b[0]) * (b[3] - b[1]) - w * h)


def match(gt, det, need):
    """点数の高い順に、いちばん重なる正解と組にする。返り値は (当たった正解の番号, 外れた検出)。"""
    used, wrong = set(), []
    for d in sorted(det, key=lambda d: -d[4]):
        best = max((g for g in range(len(gt)) if g not in used), key=lambda g: iou(gt[g], d), default=None)
        if best is not None and iou(gt[best], d) >= need:
            used.add(best)
        else:
            wrong.append(d)
    return used, wrong


def load(root, split):
    j = json.load(open(os.path.join(root, split, "_annotations.coco.json")))
    gt = {i["id"]: [] for i in j["images"]}
    for a in j["annotations"]:
        x, y, w, h = a["bbox"]; gt[a["image_id"]].append([x, y, x + w, y + h])
    return [(i, os.path.join(root, split, i["file_name"]), gt[i["id"]]) for i in j["images"]]


def score(items, dets, t, need):
    tp = fn = fp = 0
    for (_, _, g), d in zip(items, dets):
        u, w = match(g, [x for x in d if x[4] >= t], need)
        tp += len(u); fn += len(g) - len(u); fp += len(w)
    return tp, fn, fp


def main():
    a = argparse.ArgumentParser()
    a.add_argument("data"); a.add_argument("weights"); a.add_argument("out")
    a.add_argument("--size", type=int, nargs=2, default=(576, 1024))
    a.add_argument("--iou", type=float, default=0.5)
    a.add_argument("--split", default="test", help="採点する組（色違い風は test_recolor）")
    a = a.parse_args()
    from rfdetr import RFDETRSmall
    model = RFDETRSmall(resolution=tuple(a.size), pretrain_weights=a.weights)
    os.makedirs(a.out, exist_ok=True)

    def run(items):
        out = []
        for _, path, _ in items:
            r = model.predict(cv2.cvtColor(cv2.imread(path), cv2.COLOR_BGR2RGB), threshold=0.05)
            out.append([[*map(float, b), float(c)] for b, c in zip(r.xyxy, r.confidence)])
        return out

    valid, test = load(a.data, "valid"), load(a.data, a.split)
    dv = run(valid)
    f1 = lambda s: 2 * s[0] / max(1, 2 * s[0] + s[1] + s[2])
    t = max((x / 100 for x in range(10, 91, 5)), key=lambda t: (f1(score(valid, dv, t, a.iou)), t))
    t0 = time.time(); dt = run(test); ms = (time.time() - t0) * 1000 / len(test)
    print(f"しきい値 {t}（valid で決定） / 1枚 {ms:.0f} ミリ秒")
    for n, it, d in (("valid", valid, dv), (a.split, test, dt)):
        tp, fn, fp = score(it, d, t, a.iou)
        print(f"{n}: {tp + fn}匹中 {tp}匹発見、見落とし {fn}、見まちがい {fp}")
    print(f"{a.split} のしきい値ごと:", {x: score(test, dt, x, a.iou) for x in (0.2, 0.3, 0.4, 0.5, 0.6, 0.7)})
    empty = [(i, d) for i, d in zip(test, dt) if not i[2]]
    print(f"いない画面 {len(empty)}枚のうち、何か出した画面 {sum(any(x[4] >= t for x in d) for _, d in empty)}枚")
    for (info, path, g), d in zip(test, dt):
        d = [x for x in d if x[4] >= t]
        u, w = match(g, d, a.iou)
        if len(u) == len(g) and not w:
            continue
        img = cv2.imread(path)
        for k, b in enumerate(g):
            if k not in u:
                near = max((iou(b, x) for x in d), default=0)
                print(f"  見落とし {info['id']} {b} 幅{b[2] - b[0]} いちばん近い検出との重なり {near:.2f}")
            cv2.rectangle(img, b[:2], b[2:], (0, 255, 0) if k in u else (0, 0, 255), 2)
        for x in w:
            p = [int(v) for v in x[:4]]
            print(f"  見まちがい {info['id']} {p} 点数 {x[4]:.2f} 正解との重なり {max((iou(b, x) for b in g), default=0):.2f}")
            cv2.rectangle(img, p[:2], p[2:], (0, 255, 255), 2)
        cv2.imwrite(os.path.join(a.out, info["file_name"]), img)
    json.dump({"threshold": t, "test": [[i[0]["id"], d] for i, d in zip(test, dt)]}, open(os.path.join(a.out, "result.json"), "w"))


if __name__ == "__main__":
    main()
