"""どこまで回ったかを覚えて、まだ行っていない所を選ぶ。Roam.py から使う。
単独で使うと、回った所の地図を描く: python Explore.py <visits.json> <エリア> <out.png>

場所は、いちばん引いた地図の中心（センタースクエア）からの点で表す。右が東、下が南。1 点は地図の 1 画素。"""
import json, math, os, sys, time
import cv2
import numpy as np

CX, CY, RADIUS, STEP = 640, 360, 172, 26
SIDE = {"savanna": (1, 1), "coastal": (1, -1), "canyon": (-1, 1), "polar": (-1, -1)}
HERE = os.path.dirname(os.path.abspath(__file__))


def is_map(b):
    """いちばん引いた地図の画面か。丸い地図のまわりの、濃い青緑で見分ける。"""
    v = np.array([b[y, x] for y, x in ((450, 250), (300, 250), (450, 1050), (250, 1050))], float)
    return bool((np.abs(v - [93, 72, 22]).max(1) < 32).all())


def locate(b):
    """自分の顔のしるしの場所。見つからなければ None。"""
    face = cv2.imdecode(np.fromfile(os.path.join(HERE, "player_icon.png"), np.uint8), cv2.IMREAD_COLOR)
    m = cv2.matchTemplate(b[140:580, 400:880], face, cv2.TM_CCOEFF_NORMED)
    _, s, _, (x, y) = cv2.minMaxLoc(m)
    return (x + 400 + face.shape[1] / 2 - CX, y + 140 + face.shape[0] / 2 - CY) if s > .7 else None


def cells(area):
    sx, sy = SIDE[area]
    return [(sx * x, sy * y) for x in range(14, RADIUS, STEP) for y in range(14, RADIUS, STEP) if math.hypot(x, y) < RADIUS - 4]


class Visits:
    def __init__(self, path, area):
        self.path, self.area = path, area
        self.all = json.load(open(path, encoding="utf-8")) if os.path.exists(path) else []

    def add(self, kind, at, **more):
        """kind: searched（探した）、passed（通った）、failed（at へ行こうとして着けなかった）"""
        self.all.append({"time": time.strftime("%Y-%m-%d %H:%M:%S"), "area": self.area, "kind": kind, "x": round(at[0]), "y": round(at[1]), **more})
        json.dump(self.all, open(self.path, "w", encoding="utf-8"), ensure_ascii=False, indent=0)

    def state(self, cell):
        """そのます目を探した回数と、着けなかった回数。"""
        near = [v for v in self.all if v["area"] == self.area and math.hypot(v["x"] - cell[0], v["y"] - cell[1]) < STEP * .62]
        return sum(v["kind"] == "searched" for v in near), sum(v["kind"] == "failed" for v in near)

    def next(self, at):
        """まだ探していない、いちばん近います目。着けなかった所は後回しにし、2 回だめならあきらめる。無ければ None。"""
        todo = [(f * 400 + math.hypot(c[0] - at[0], c[1] - at[1]), c) for c in cells(self.area) for n, f in [self.state(c)] if not n and f < 2]
        return min(todo)[1] if todo else None

    def summary(self):
        s = [self.state(c) for c in cells(self.area)]
        return sum(n > 0 for n, _ in s), sum(not n and f > 1 for n, f in s), len(s)


def heading(a, b):
    """a から b への方角（北が 0、東が 90）。"""
    return math.degrees(math.atan2(b[0] - a[0], a[1] - b[1]))


def main():
    v = Visits(sys.argv[1], sys.argv[2])
    z = 4
    back = cv2.imdecode(np.fromfile(os.path.join(os.path.dirname(v.path) or ".", "map.png"), np.uint8), cv2.IMREAD_COLOR)
    o = cv2.resize(back[CY - 200:CY + 200, CX - 200:CX + 200], None, fx=z, fy=z, interpolation=cv2.INTER_CUBIC)
    p = lambda x, y: (int((x + 200) * z), int((y + 200) * z))
    for c in cells(v.area):
        n, f = v.state(c)
        color = (60, 180, 60) if n else (40, 40, 220) if f > 1 else (200, 200, 200)
        cv2.rectangle(o, p(c[0] - STEP / 2 + 1, c[1] - STEP / 2 + 1), p(c[0] + STEP / 2 - 1, c[1] + STEP / 2 - 1), color, 3)
    for e in v.all:
        if e["area"] == v.area and e["kind"] != "failed":
            cv2.circle(o, p(e["x"], e["y"]), 9 if e["kind"] == "searched" else 4, (0, 0, 0), -1)
            cv2.circle(o, p(e["x"], e["y"]), 7 if e["kind"] == "searched" else 3, (60, 220, 60) if e["kind"] == "searched" else (255, 255, 255), -1)
    sx, sy = SIDE[v.area]
    o = o[(0 if sy < 0 else 190 * z):(210 * z if sy < 0 else None), (0 if sx < 0 else 190 * z):(210 * z if sx < 0 else None)]
    cv2.imencode(".png", o)[1].tofile(sys.argv[3])
    print("探した %d、着けなかった %d、全部 %d" % v.summary())


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
