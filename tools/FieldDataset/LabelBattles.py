"""FieldCheck の battles で見つけた戦闘から、ぶつかった相手の切り抜きに種類の名前を付けて貯める。

使い方: python LabelBattles.py <記録の親フォルダ> <出力フォルダ> <battles.csv> [<battles.csv> ...]
出力: crops/<名前>/*.jpg、closeups/<名前>/*.jpg（戦闘の始まりの大写し）、labels.csv（画像・枠・名前・色）、check.jpg（人が確かめる一覧。左が戦闘の始まりの大写し、右が付けた枠）

1. 既製の RF-DETR（COCO、追加の学習なし）で、画面の生き物らしい物を全部見つける。名前は信じず、場所だけ使う。
2. 戦闘の始まりは相手だけが大写しになるので、その色と、AI の中の特徴（形や模様）を覚える。夜は色だけでは比べにくい。
3. ぶつかる直前の画面で、プレイヤーの近くにいて、色と特徴がいちばん似た枠を相手とみなし、前の画面へたどる。
名前があいまい、似た候補がほかにもある、プレイヤーと重なる、のどれかなら使わない。
"""
import argparse, csv, os, sys

os.environ.setdefault("RF_HOME", "D:/AutoGameAI/models")
import cv2
import numpy as np

W, H = 1280, 720
PERSON, BACKPACK = 1, 27


def read(path):
    try:
        b = cv2.imdecode(np.fromfile(path, np.uint8), cv2.IMREAD_COLOR)
    except (OSError, cv2.error):
        return None
    return b if b is not None and b.shape[:2] == (H, W) else None


def is_field(b):
    """右下のミニマップの真ん中の黄色い丸があるか（アプリの FieldScreen と同じ見方）。"""
    c = b[598:603, 1158:1163].reshape(-1, 3).mean(0)
    return c[2] > 200 and c[1] > 150 and c[0] < 60


def has_battle_frame(b):
    h = cv2.cvtColor(np.vstack([b[:2], b[-2:]]), cv2.COLOR_BGR2HSV)
    return ((h[..., 0] > 15) & (h[..., 0] < 35) & (h[..., 1] > 140) & (h[..., 2] > 140)).mean() > .15


def area(x):
    return (x[2] - x[0]) * (x[3] - x[1])


def iou(a, b):
    w, h = min(a[2], b[2]) - max(a[0], b[0]), min(a[3], b[3]) - max(a[1], b[1])
    return 0 if w <= 0 or h <= 0 else w * h / (area(a) + area(b) - w * h)


def colors(b, box):
    """枠の中の色から、すぐ外側（背景）の色を引いた分布。"""
    x1, y1, x2, y2 = (int(v) for v in box[:4])
    w, h = x2 - x1, y2 - y1
    X1, Y1, X2, Y2 = max(0, x1 - w // 4), max(0, y1 - h // 4), min(W, x2 + w // 4), min(H, y2 + h // 4)
    p = cv2.cvtColor(b[Y1:Y2, X1:X2], cv2.COLOR_BGR2HSV).astype(int)
    hue, sat, val = p[..., 0], p[..., 1], p[..., 2]
    i = np.where(sat < 50, 90 + np.minimum(val // 43, 5), (hue // 6) * 3 + np.digitize(sat, [100, 160]))
    i = np.where(val < 30, 96, i)
    inner = np.zeros(i.shape, bool)
    inner[y1 - Y1:y2 - Y1, x1 - X1:x2 - X1] = True
    f = np.bincount(i[inner], minlength=97) / max(1, inner.sum())
    if (~inner).sum() > 50:
        f = np.clip(f - np.bincount(i[~inner], minlength=97) / (~inner).sum(), 0, None)
    return f / max(f.sum(), 1e-6), f.sum()


def similar(a, b):
    return float(np.minimum(a, b).sum())


def same_object(a, b):
    """重なっているか、片方がもう片方の中にあるか。"""
    w, h = min(a[2], b[2]) - max(a[0], b[0]), min(a[3], b[3]) - max(a[1], b[1])
    return w > 0 and h > 0 and w * h > .5 * min(area(a), area(b))


class Finder:
    def __init__(self, root, weights):
        import torch
        from rfdetr import RFDETRSmall
        self.torch, self.root, self.images, self.boxes = torch, root, {}, {}
        self.model = RFDETRSmall(resolution=(576, 1024), pretrain_weights=weights)

        self.net = self.model.model.model.cuda().eval()

    def feature(self, b, box):
        """枠の中の特徴。RF-DETR の土台（DINOv2）の出力を平均した、長さ 1 のベクトル。"""
        part = b[int(box[1]):int(box[3]), int(box[0]):int(box[2])]
        h, w = part.shape[:2]
        n = max(h, w)
        square = np.full((n, n, 3), 114, np.uint8)
        square[(n - h) // 2:(n - h) // 2 + h, (n - w) // 2:(n - w) // 2 + w] = part
        x = cv2.resize(square, (256, 256), interpolation=cv2.INTER_AREA)[..., ::-1] / 255.
        x = ((x - [.485, .456, .406]) / [.229, .224, .225]).transpose(2, 0, 1)[None]
        with self.torch.no_grad():
            out = self.net.backbone[0].encoder(self.torch.tensor(x, dtype=self.torch.float32).cuda())
        v = out[-1].float().mean((2, 3)).flatten().cpu().numpy()
        return v / np.linalg.norm(v)

    def score(self, f, box, ref):
        """大写しの相手と似ている度合い。特徴は、ちがう物どうしでも 0.55〜0.75 になるので、0.7 を引いて足す。"""
        color, mass = colors(self.images[f], box)
        return similar(color, ref[0]) + 1.5 * (float(self.feature(self.images[f], box) @ ref[1]) - .7) if mass > .1 else -1

    def load(self, session, frames):
        """まとめて見つけておく。次の戦闘では前の画像は要らないので捨てる。"""
        self.images = {f: b for f in frames if (b := read(f"{self.root}/{session}/frames/{f:06d}.jpg")) is not None}
        self.boxes, order = {}, list(self.images)
        for k in range(0, len(order), 4):
            part = order[k:k + 4]
            with self.torch.autocast("cuda", self.torch.float16):
                found = self.model.predict([self.images[f][..., ::-1].copy() for f in part], threshold=.1)
            for f, d in zip(part, found if isinstance(found, list) else [found]):
                self.boxes[f] = [[*map(float, x), float(s), int(c)] for x, s, c in zip(d.xyxy, d.confidence, d.class_id)]

    def creatures(self, f):
        """人・リュック・ミニマップを除く。"""
        return [[max(0, x[0]), max(0, x[1]), min(W, x[2]), min(H, x[3]), *x[4:]] for x in self.boxes.get(f, [])
                if x[5] not in (PERSON, BACKPACK) and not (x[0] > 1020 and x[1] > 470)]

    def player(self, f):
        people = [x for x in self.boxes.get(f, []) if x[5] == PERSON and 480 < (x[0] + x[2]) / 2 < 800]
        x = max(people, key=lambda x: x[4], default=[600, 350, 680, 650])
        return (x[0] + x[2]) / 2, (x[1] + x[3]) / 2


def closeup(finder, first, last):
    """相手の大写し。((平均の色, 特徴), 見本の画像の番号, 枠, 全部の (番号, 枠))"""
    out = []
    for f in range(first + 5, last, 2):
        b = finder.images.get(f)
        if b is None or is_field(b):
            continue
        if has_battle_frame(b):
            break
        big = [x for x in finder.creatures(f) if 2500 < area(x) < .85 * W * H
               and x[0] < 800 and x[2] > 480 and x[1] < 520 and x[3] > 200]
        if big:
            # 相手は画面の真ん中に大写しになる。端に写った別のポケモンは、大きくても使わない。
            x = max(big, key=lambda x: area(x) * x[4])
            h, mass = colors(b, x)
            if mass > .15:
                out.append((h, f, x))
    if not out:
        return None
    feature = np.mean([finder.feature(finder.images[f], x) for _, f, x in out], 0)
    return (np.mean([o[0] for o in out], 0), feature / np.linalg.norm(feature)), *out[len(out) // 2][1:], [o[1:] for o in out]


def rides_along(finder, f, field, box):
    """2〜3 秒前の画面でも、同じ所に同じ姿があるか。あれば、ぶつかった相手ではなく、乗っているライドポケモン。"""
    for g in (field - 14, field - 12, field - 10):
        b = finder.images.get(g)
        if b is None or not is_field(b):
            continue
        v = finder.feature(finder.images[f], box)
        if any(float(v @ finder.feature(b, x)) > .85 for x in finder.creatures(g) if iou(x, box) > .5):
            return True
    return False


def contact(finder, field, ref):
    """ぶつかる直前の画面の、相手の枠。決められなければ理由を返す。"""
    for f in (field, field - 2, field - 4):
        b = finder.images.get(f)
        if b is None or not is_field(b):
            continue
        px, py = finder.player(f)
        found, unsure = [], []
        for x in finder.creatures(f):
            near = max(0, x[0] - px - 120, px - 120 - x[2]) < 160 and x[3] > 250
            if area(x) < 400 or not near:
                continue
            score = finder.score(f, x, ref)
            over = x[0] < px < x[2] and x[1] < py < x[3]   # プレイヤーやライドポケモンを囲んでいるかもしれない
            if score > .5 and rides_along(finder, f, field, x):
                continue
            if score > (.85 if over else .7):   # 0.7 より下は、隠れた相手のそばの別のポケモンだったことがある
                found.append((score, x))
            elif score > .5:
                unsure.append((score, x))
        found.sort(key=lambda t: -t[0])
        if not found:
            continue
        # 近くの小さい枠より、プレイヤーに重なった大きな相手のほうが本物のことがある。
        if any(area(x) > 3 * area(found[0][1]) for _, x in unsure):
            return "似た候補がほかにもいる"
        rivals = [t for t in found[1:] if t[0] > found[0][0] - .15 and not same_object(t[1], found[0][1])]
        # 同じ相手に枠がいくつも付くので、AI がいちばん自信のある枠を使う。
        box = max((t[1] for t in found if iou(t[1], found[0][1]) > .3), key=lambda x: x[4])
        return (f, box, found[0][0]) if not rivals else "似た候補がほかにもいる"
    return "近くに似た色の枠がない"


def main():
    a = argparse.ArgumentParser()
    a.add_argument("records"); a.add_argument("out"); a.add_argument("battles", nargs="+")
    a.add_argument("--weights", default="D:/AutoGameAI/models/rf-detr-small.pth")
    a = a.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    rows = [r for p in a.battles for r in csv.DictReader(open(p, encoding="utf-8-sig"))]
    finder, labels, cells, skipped = Finder(a.records, a.weights), [], [], {}
    for no, r in enumerate(rows):
        field, command = int(r["last_field"]), int(r["first_command"])
        # 名前は、2 回以上読めて、ほかの名前が一度も出ていない時だけ使う。1 秒 1 枚の記録は、大写しが写らないので使わない。
        why = None if r["name"] and "/" not in r["names"] and int(r["votes"]) >= 2 else "名前があいまい"
        why = why or (None if field >= 0 and command - field > 12 else "ぶつかる前の画像がない")
        if not why:
            finder.load(r["session"], sorted({*range(field - 14, field + 1, 2), *range(field + 5, min(command, field + 16), 2)}))
            ref = closeup(finder, field, min(command, field + 16))
            hit = contact(finder, field, ref[0]) if ref else "大写しが見つからない"
            why = hit if isinstance(hit, str) else None
        if why:
            skipped[why] = skipped.get(why, 0) + 1
            continue
        f, box, score = hit
        track = [(f, box, score)]
        for g in range(f - 2, field - 15, -2):
            b = finder.images.get(g)
            if b is None or not is_field(b):
                break
            last, (px, py) = track[-1][1], finder.player(g)
            # 近づくにつれて大きくなるので、重なりか、中心の近さでたどる。
            size = max(last[2] - last[0], last[3] - last[1])
            near = [x for x in finder.creatures(g) if area(x) > 300 and not (x[0] < px < x[2] and x[1] < py < x[3]) and .25 < area(x) / area(last) < 4 and
                    (iou(x, last) > .2 or np.hypot(x[0] + x[2] - last[0] - last[2], x[1] + x[3] - last[1] - last[3]) / 2 < size * .8)]
            best = max(((finder.score(g, x, ref[0]), x) for x in near), key=lambda t: t[0], default=(0, None))
            if best[0] < .45:
                break
            track.append((g, best[1], best[0]))
        # 大写しも、名前の付いた見本として残す（labels.csv には入れない）。
        folder = os.path.join(a.out, "closeups", r["name"])
        os.makedirs(folder, exist_ok=True)
        for g, x in ref[3]:
            x1, y1, x2, y2 = (int(v) for v in x[:4])
            cv2.imencode(".jpg", finder.images[g][y1:y2, x1:x2], [1, 92])[1].tofile(os.path.join(folder, f"{r['session'][:15]}_{field:06d}_{g:06d}.jpg"))
        folder = os.path.join(a.out, "crops", r["name"])
        os.makedirs(folder, exist_ok=True)
        for g, x, s in track:
            x1, y1, x2, y2 = (int(v) for v in x[:4])
            file = f"{r['session'][:15]}_{g:06d}.jpg"
            cv2.imencode(".jpg", finder.images[g][y1:y2, x1:x2], [1, 95])[1].tofile(os.path.join(folder, file))
            labels.append([r["name"], r["color"], no, r["session"], g, x1, y1, x2, y2, round(s, 3), file])
        for g, x in ((ref[1], ref[2]), (f, box), track[-1][:2]):
            b = finder.images[g].copy()
            cv2.rectangle(b, (int(x[0]), int(x[1])), (int(x[2]), int(x[3])), (0, 0, 255), 5)
            b = cv2.resize(b, (256, 144), interpolation=cv2.INTER_AREA)
            cv2.putText(b, f"{no} {score:.2f} x{len(track)}", (3, 14), 0, .45, (0, 255, 255), 1)
            cells.append(b)
    os.makedirs(a.out, exist_ok=True)
    with open(os.path.join(a.out, "labels.csv"), "w", encoding="utf-8-sig", newline="") as f:
        csv.writer(f).writerows([["name", "color", "battle", "session", "frame", "x1", "y1", "x2", "y2", "similar", "file"], *labels])
    if cells:
        cells += [np.zeros_like(cells[0])] * (-len(cells) % 6)
        cv2.imencode(".jpg", np.vstack([np.hstack(cells[k:k + 6]) for k in range(0, len(cells), 6)]))[1].tofile(os.path.join(a.out, "check.jpg"))
    count = {}
    for n, _, no, *_ in labels:
        count.setdefault(n, []).append(no)
    print(f"戦闘 {len(rows)} 回のうち {len({l[2] for l in labels})} 回に付けた。切り抜き {len(labels)} 枚")
    print("、".join(f"{n} {len(set(v))}回{len(v)}枚" for n, v in sorted(count.items(), key=lambda t: -len(t[1]))))
    print("使わなかった:", "、".join(f"{k} {v}" for k, v in skipped.items()))


if __name__ == "__main__":
    main()
