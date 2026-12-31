"""枠の下書き(labels.json)から、学習用の画像一式(COCO形式)と、人が確認する一覧を作る。

使い方: python BuildDataset.py <記録フォルダ> <labels.json> <出力フォルダ> [--name dondozo]
labels.json: {"フレーム番号": [場面番号, [[x1, y1, x2, y2], ...]], ...}  枠が空なら「いない画面」。
3つ目に "train" などと書くと、場面の分け方によらずその組に入れる
"""
import argparse, json, os, shutil
import cv2
import numpy as np

W, H, CW, CH, COLS, ROWS = 1280, 720, 320, 214, 6, 8


def crop(img, box, no):
    """枠のまわりを切り抜き、枠と番号を描く。"""
    x1, y1, x2, y2 = box
    cx, cy = (x1 + x2) // 2, (y1 + y2) // 2
    r = int(max(x2 - x1, (y2 - y1) * CW / CH, 50) * 0.65)
    rh = r * CH // CW
    pad = cv2.copyMakeBorder(img, rh, rh, r, r, cv2.BORDER_CONSTANT)
    s = CW / (2 * r)
    out = cv2.resize(pad[cy:cy + 2 * rh, cx:cx + 2 * r], (CW, CH))
    p = lambda x, y: (int((x - cx + r) * s), int((y - cy + rh) * s))
    cv2.rectangle(out, p(x1, y1), p(x2, y2), (0, 255, 255), 1)
    cv2.rectangle(out, (0, 0), (52, 26), (0, 0, 0), -1)
    cv2.putText(out, str(no), (4, 20), cv2.FONT_HERSHEY_SIMPLEX, 0.65, (255, 255, 255), 2)
    return out


def recolor(img, boxes, rng):
    """枠の中の青い体を色違いの色に塗り替える（明るい青→黄色、濃い青→白。ポケモンHOMEの絵の色に合わせた）。
    明るさと影は元の画像のまま。本物の色違いの画面ではないので、本物で確かめるまでの代わり。"""
    out = img.copy()
    for x1, y1, x2, y2 in boxes:
        w, h = x2 - x1, y2 - y1
        X0, Y0, X1, Y1 = max(0, x1 - w // 3), max(0, y1 - h // 2), min(W, x2 + w // 3), min(H, y2 + h // 2)
        sub = out[Y0:Y1, X0:X1].copy()
        m = np.zeros(sub.shape[:2], np.uint8)
        try:
            cv2.grabCut(sub, m, (x1 - X0, y1 - Y0, w - 1, h - 1), np.zeros((1, 65)), np.zeros((1, 65)), 6, cv2.GC_INIT_WITH_RECT)
        except cv2.error:
            continue
        hsv = cv2.cvtColor(sub, cv2.COLOR_BGR2HSV)
        fish = (m == 1) | (m == 3)
        blue = fish & (hsv[..., 0] > 85) & (hsv[..., 0] < 130) & (hsv[..., 1] > 70)
        if blue.sum() < 30:
            continue
        f = sub.astype(np.float32)
        # 腹やひれの白い所を、その場の光の色とみなす（無ければ夜の標準的な色）
        white = fish & (hsv[..., 1] < 70)
        light = np.percentile(f[white], 80, axis=0) if white.sum() > 30 else np.array([205.0, 190.0, 185.0])
        level, _ = cv2.threshold(f[..., 0][blue].astype(np.uint8).reshape(-1, 1), 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
        k = 1 / (1 + np.exp(-(f[..., 0] - level) / 8))[..., None]          # 1=明るい青、0=濃い青
        high, low = np.percentile(f[..., 0][blue], 90), np.percentile(f[..., 0][blue], 20)
        yellow = light * np.array([0.22, 0.88, 0.95]) * rng.uniform(0.9, 1.05, 3) * np.clip(f[..., 0:1] / high, 0.3, 1.1)
        pale = light * np.array([1.0, 0.95, 0.95]) * rng.uniform(0.9, 1.03, 3) * np.clip(f[..., 0:1] / max(low, 1) * 0.85, 0.5, 1.05)
        color = np.clip(yellow * k + pale * (1 - k), 0, 255)
        soft = cv2.GaussianBlur(blue.astype(np.float32), (3, 3), 0)[..., None]
        out[Y0:Y1, X0:X1] = (f * (1 - soft) + color * soft).astype(np.uint8)
    return out


def main():
    a = argparse.ArgumentParser()
    a.add_argument("record"); a.add_argument("labels"); a.add_argument("out")
    a.add_argument("--name", default="dondozo")
    a.add_argument("--recolor", action="store_true", help="色違い風に塗り替えた画像も足す（test の分は test_recolor に分ける）")
    a = a.parse_args()
    rng = np.random.default_rng(0)
    labels = {int(k): v for k, v in json.load(open(a.labels)).items()}
    # 似た画面が別々の組に入らないよう、場面ごとに分ける（10場面のうち test 2・valid 1・train 7）
    free = [v for v in labels.values() if len(v) == 2]
    scenes = sorted({v[0] for v in free if v[1]})
    others = sorted({v[0] for v in free} - set(scenes))
    held = set(scenes[2::5]) | set(others[2::5])        # 最後の採点だけに使う
    pick = set(scenes[4::10]) | set(others[4::10])      # 学習の途中で良い重みを選ぶのに使う
    sets = {s: {"images": [], "annotations": [], "categories": [{"id": 1, "name": a.name}]} for s in ("train", "valid", "test") + (("test_recolor",) if a.recolor else ())}
    for d in list(sets) + ["check/full"]:
        os.makedirs(os.path.join(a.out, d), exist_ok=True)
    cells, index, no = [], [], 0
    for f in sorted(labels):
        ep, boxes = labels[f][:2]
        s = labels[f][2] if len(labels[f]) == 3 else "test" if ep in held else "valid" if ep in pick else "train"
        src, fn = os.path.join(a.record, "frames", f"{f:06d}.jpg"), f"{f:06d}.jpg"
        img = cv2.imread(src)
        if img is None or img.shape[:2] != (H, W):
            raise SystemExit(f"読めない画像: {src}")
        shutil.copy2(src, os.path.join(a.out, s, fn))
        sets[s]["images"].append({"id": f, "file_name": fn, "width": W, "height": H, "scene": ep})
        full = img.copy()
        for b in boxes:
            x1, y1, x2, y2 = b
            if not (0 <= x1 < x2 <= W and 0 <= y1 < y2 <= H):
                raise SystemExit(f"枠がおかしい: {f} {b}")
            no += 1
            sets[s]["annotations"].append({"id": no, "image_id": f, "category_id": 1, "iscrowd": 0,
                                           "bbox": [x1, y1, x2 - x1, y2 - y1], "area": (x2 - x1) * (y2 - y1)})
            cells.append(crop(img, b, no)); index.append(f"{no},{f},{s},{x1},{y1},{x2},{y2}")
            cv2.rectangle(full, (x1, y1), (x2, y2), (0, 255, 255), 2)
            cv2.putText(full, str(no), (x1, max(16, y1 - 5)), cv2.FONT_HERSHEY_SIMPLEX, 0.6, (0, 255, 255), 2)
        if boxes and a.recolor:
            rs, rid, rfn = "test_recolor" if s == "test" else s, f + 1000000, f"{f:06d}_recolor.jpg"
            cv2.imwrite(os.path.join(a.out, rs, rfn), recolor(img, boxes, rng), [cv2.IMWRITE_JPEG_QUALITY, 95])
            sets[rs]["images"].append({"id": rid, "file_name": rfn, "width": W, "height": H, "scene": ep})
            for x1, y1, x2, y2 in boxes:
                sets[rs]["annotations"].append({"id": 1000000 + len(sets[rs]["annotations"]), "image_id": rid, "category_id": 1,
                                                "iscrowd": 0, "bbox": [x1, y1, x2 - x1, y2 - y1], "area": (x2 - x1) * (y2 - y1)})
        if boxes:
            cv2.imwrite(os.path.join(a.out, "check/full", fn), full)
    for s, d in sets.items():
        json.dump(d, open(os.path.join(a.out, s, "_annotations.coco.json"), "w"))
        pos = len({x["image_id"] for x in d["annotations"]})
        print(s, "いる", pos, "いない", len(d["images"]) - pos, "枠", len(d["annotations"]))
    n = COLS * ROWS
    for k in range(0, len(cells), n):
        t = cells[k:k + n]; t += [np.zeros((CH, CW, 3), np.uint8)] * (-len(t) % COLS)
        cv2.imwrite(os.path.join(a.out, "check", f"check_{k // n + 1}.jpg"),
                    np.vstack([np.hstack(t[j:j + COLS]) for j in range(0, len(t), COLS)]), [cv2.IMWRITE_JPEG_QUALITY, 88])
    open(os.path.join(a.out, "check", "index.csv"), "w").write("no,frame,set,x1,y1,x2,y2\n" + "\n".join(index))


main()
