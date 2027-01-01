"""LabelBattles.py の切り抜きで、種類を見分ける AI を学習し、学習に使っていない戦闘で正しく当たるかを確かめる。

使い方: python TrainSpecies.py <出力フォルダ> <LabelBattles の出力> [<LabelBattles の出力> ...]
出力: report.md（当たった割合、種類ごと、まちがえた組）、species.pt（全部の戦闘で学習した物）

画像の特徴は、既製の RF-DETR の土台（DINOv2、追加の学習なし）で取り出し、その上の小さい分類だけを学習する。
同じ戦闘の画像はよく似ているので、確かめる時は、その戦闘の画像（大写しも）を全部、学習から外す。
"""
import argparse, collections, csv, glob, os, sys

os.environ.setdefault("RF_HOME", "D:/AutoGameAI/models")
import cv2
import numpy as np
import torch
import torch.nn.functional as F

SIZE = 256


def dropped(folder):
    """check.jpg を見て、まちがいだと分かった戦闘の番号。出力フォルダの drop.txt に、空白か改行で区切って書く。"""
    path = os.path.join(folder, "drop.txt")
    return set(open(path, encoding="utf-8").read().split()) if os.path.exists(path) else set()


def load(path):
    return squared(cv2.imdecode(np.fromfile(path, np.uint8), cv2.IMREAD_COLOR))


def squared(b):
    h, w = b.shape[:2]
    n = max(h, w)
    square = np.full((n, n, 3), 114, np.uint8)
    square[(n - h) // 2:(n - h) // 2 + h, (n - w) // 2:(n - w) // 2 + w] = b
    return cv2.resize(square, (SIZE, SIZE), interpolation=cv2.INTER_AREA if n > SIZE else cv2.INTER_LINEAR)


def variants(b, small):
    """左右を入れ替えた物と、明るさを変えた物、フィールドで遠くにいる時のように粗くした物。"""
    out = [b, b[:, ::-1], np.clip(b * .6, 0, 255).astype(np.uint8), np.clip(b * 1.3, 0, 255).astype(np.uint8)[:, ::-1]]
    if small:
        out += [cv2.resize(cv2.resize(x, (n, n), interpolation=cv2.INTER_AREA), (SIZE, SIZE)) for n, x in ((48, b), (80, b[:, ::-1]))]
    return out


class Features:
    def __init__(self, weights=None, model=None):
        from rfdetr import RFDETRSmall
        model = model or RFDETRSmall(resolution=(576, 1024), pretrain_weights=weights)
        self.net = model.model.model.cuda().eval().backbone[0].encoder

    @torch.no_grad()
    def __call__(self, images):
        out = []
        for k in range(0, len(images), 32):
            x = np.stack([i[..., ::-1] for i in images[k:k + 32]]) / 255.
            x = torch.tensor(((x - [.485, .456, .406]) / [.229, .224, .225]).transpose(0, 3, 1, 2), dtype=torch.float32).cuda()
            out.append(F.normalize(torch.cat([F.normalize(v.float().mean((2, 3)), dim=1) for v in self.net(x)], 1), dim=1))
        return torch.cat(out)


class Known:
    """もう何回も戦った種類だと、自信を持って言えるか（Roam.py が、知らない種類を先に追うために使う）。"""
    def __init__(self, model, path, enough=6, sure=.7):
        d = torch.load(path)
        self.features, self.w, self.b, self.sure, self.names = Features(model=model), d["weight"].cuda(), d["bias"].cuda(), sure, d["names"]
        self.done = [d["battles"][n] >= enough for n in d["names"]]

    def __call__(self, image, boxes):
        """枠ごとに、十分集まった種類ならその名前、それ以外なら None。"""
        if not boxes:
            return []
        p = (20 * self.features([squared(image[max(0, int(y1)):int(y2), max(0, int(x1)):int(x2)]) for x1, y1, x2, y2 in boxes]) @ self.w.T + self.b).softmax(1)
        return [self.names[k] if v >= self.sure and self.done[k] else None for v, k in zip(*(t.tolist() for t in p.max(1)))]


def fit(x, y, weight, classes):
    """種類ごとの枚数の差は、重みでならす。"""
    w = torch.zeros(classes, x.shape[1], device=x.device, requires_grad=True)
    b = torch.zeros(classes, device=x.device, requires_grad=True)
    o = torch.optim.Adam([w, b], .05)
    for _ in range(150):
        loss = (F.cross_entropy(20 * x @ w.T + b, y, reduction="none") * weight).sum() / weight.sum() + 2e-3 * (w ** 2).sum()
        o.zero_grad(); loss.backward(); o.step()
    return w.detach(), b.detach()


def main():
    a = argparse.ArgumentParser()
    a.add_argument("out"); a.add_argument("labels", nargs="+")
    a.add_argument("--weights", default="D:/AutoGameAI/models/rf-detr-small.pth")
    a = a.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    items = []   # (名前, 戦闘, ファイル, 大写しか)
    for folder in a.labels:
        contact, drop = {}, dropped(folder)
        rows = [r for r in csv.DictReader(open(os.path.join(folder, "labels.csv"), encoding="utf-8-sig")) if r["battle"] not in drop]
        for r in rows:
            key = (folder, r["battle"])
            contact[key] = max(contact.get(key, 0), int(r["frame"]))
            items.append((r["name"], key, os.path.join(folder, "crops", r["name"], r["file"]), False))
        where = {}
        for r in rows:
            where[(r["session"][:15], r["name"], r["battle"])] = contact[(folder, r["battle"])]
        for path in glob.glob(os.path.join(folder, "closeups", "*", "*.jpg")):
            name, file = os.path.basename(os.path.dirname(path)), os.path.basename(path)
            # 大写しのファイル名には、ぶつかる直前の番号が入っている。切り抜きの番号は、それと同じか少し前。
            near = [k for k, f in where.items() if k[0] == file[:15] and k[1] == name and 0 <= int(file[16:22]) - f <= 4]
            if near:
                items.append((name, (folder, near[0][2]), path, True))
    names = sorted({i[0] for i in items})
    battles = sorted({i[1] for i in items})
    per = collections.Counter(name for name, _ in {(i[0], i[1]) for i in items})
    images, owner = [], []
    for n, (name, battle, path, close) in enumerate(items):
        for v, image in enumerate(variants(load(path), close)):
            images.append(image); owner.append((n, v))
    x = Features(a.weights)(images)
    y = torch.tensor([names.index(items[n][0]) for n, _ in owner]).cuda()
    group = np.array([battles.index(items[n][1]) for n, _ in owner])
    plain = np.array([v == 0 and not items[n][3] for n, v in owner])
    # 1 回の戦闘の重みを同じにし、種類ごとの合計もそろえる。
    counts = np.bincount(group)
    weight = torch.tensor([1 / counts[g] / per[items[n][0]] for (n, _), g in zip(owner, group)], dtype=torch.float32).cuda()
    hits, wrong, sure = collections.defaultdict(list), [], []
    for g in range(len(battles)):
        test = group == g
        name = names[int(y[torch.tensor(test).cuda()][0])]
        if per[name] < 2 or not (test & plain).any():
            continue
        keep = torch.tensor(~test).cuda()
        w, b = fit(x[keep], y[keep], weight[keep], len(names))
        p = (20 * x[torch.tensor(test & plain).cuda()] @ w.T + b).softmax(1).mean(0)
        best = int(p.argmax())
        hits[name].append(names[best] == name)
        sure.append((float(p[best]), names[best] == name))
        if names[best] != name:
            wrong.append((name, names[best], float(p[best]), f"{os.path.basename(battles[g][0])} の {battles[g][1]}"))
    # まるごと抜いた種類（＝初めて見る種類）を、もう十分集まった種類だと思いこむ割合。
    done, fooled, shown = {n for n in names if per[n] >= 6}, [], [0, 0]
    for n in names:
        keep = y != names.index(n)
        w, b = fit(x[keep], y[keep], weight[keep], len(names))
        p, k = (20 * x[torch.tensor(plain).cuda() & ~keep] @ w.T + b).softmax(1).max(1)
        bad = sum(v >= .7 and names[i] in done for v, i in zip(p.tolist(), k.tolist()))
        shown[0] += bad; shown[1] += len(p)
        if bad:
            fooled.append(f"{n} {bad}/{len(p)} 枚")
    os.makedirs(a.out, exist_ok=True)
    w, b = fit(x, y, weight, len(names))
    torch.save({"names": names, "weight": w.cpu(), "bias": b.cpu(), "size": SIZE, "battles": dict(per)}, os.path.join(a.out, "species.pt"))
    total = [h for v in hits.values() for h in v]
    lines = ["# 種類の見分け", "", f"学習に使っていない戦闘で確かめた結果: **{len(total)} 回のうち {sum(total)} 回正しい**"
             f"（{len(names)} 種類から 1 つを選ぶ。2 回以上戦った {len(hits)} 種類で確かめた）", "", "| ポケモン | 戦闘 | 正しい |", "|---|---|---|"]
    lines += [f"| {n} | {per[n]} | {f'{sum(hits[n])}/{len(hits[n])}' if n in hits else '1 回だけなので確かめられない'} |" for n in sorted(names, key=lambda n: -per[n])]
    for limit in (.5, .7, .9):
        s = [h for p, h in sure if p >= limit]
        lines += ["", f"自信が {limit:.0%} 以上の時だけ答えると、{len(s)}/{len(sure)} 回答え、{sum(s)} 回正しい。"]
    lines += ["", "まちがい: " + ("、".join(f"{n}→{m}（{p:.0%}、{at}）" for n, m, p, at in wrong) or "なし")]
    lines += ["", f"学習から種類ごと抜いた時に、十分集まった種類だと 70% 以上で思いこんだ画像: {shown[0]}/{shown[1]} 枚（{'、'.join(fooled)}）"]
    open(os.path.join(a.out, "report.md"), "w", encoding="utf-8").write("\n".join(lines) + "\n")
    print("\n".join(lines))


if __name__ == "__main__":
    main()
