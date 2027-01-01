"""エリアごとに、どのポケモンの画像がどれだけ集まったかを表にする。

使い方: python AreaProgress.py <terarium_areas.json> <areas.csv> <出力フォルダ> <LabelBattles の出力フォルダ> [...] [--need 8]
areas.csv: session,area（記録フォルダの名前と、歩いたエリアの id か名前。1 回の記録は 1 つのエリアだけで撮る）
出力: progress.md（表）、missing.csv（足りない種類の一覧）

数えるのは「戦闘の回数」。1 回の戦闘の切り抜きは似ているので、枚数が多くても 1 回分とみなす。
戦闘の画面には種類の名前しか出ないので、姿（アローラなど）は、そのエリアにいる姿で決める。
ほかの場所（パルデアなど）で撮った分は、ふつうの姿の時だけ「ほか」に出す。集まった数には入れない。
"""
import argparse, csv, json, os, sys


def main():
    a = argparse.ArgumentParser()
    a.add_argument("areas_json"); a.add_argument("sessions"); a.add_argument("out"); a.add_argument("labels", nargs="+")
    a.add_argument("--need", type=int, default=8, help="1 種類に要る戦闘の回数")
    a = a.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    areas = json.load(open(a.areas_json, encoding="utf-8"))["areas"]
    ids = {k: x["id"] for x in areas for k in (x["id"], x["name"])}
    where = {}
    for r in csv.DictReader(open(a.sessions, encoding="utf-8-sig")):
        if r["area"] not in ids:
            sys.exit(f"エリアの名前が分かりません: {r['area']}（{r['session']}）")
        where[r["session"]] = ids[r["area"]]

    # got[(エリア, 名前)] = {(記録, 戦闘の番号): 枚数}。同じ記録を 2 回渡しても、ファイル名で重なりを除く。
    got, seen = {}, set()
    for folder in a.labels:
        # check.jpg を見て、まちがいだと分かった戦闘は、drop.txt に番号を書いて外す。
        drop = os.path.join(folder, "drop.txt")
        drop = set(open(drop, encoding="utf-8").read().split()) if os.path.exists(drop) else set()
        for r in csv.DictReader(open(os.path.join(folder, "labels.csv"), encoding="utf-8-sig")):
            if r["battle"] in drop or (r["session"], r["file"]) in seen:
                continue
            seen.add((r["session"], r["file"]))
            battles = got.setdefault((where.get(r["session"]), r["name"]), {})
            key = (r["session"], folder, r["battle"])
            battles[key] = battles.get(key, 0) + 1

    lines, missing, strangers = ["# エリアごとの集まり具合", "", f"1 種類につき戦闘 {a.need} 回で「十分」と数える。", "",
                                 "| エリア | 十分 | 途中 | まだ | 全部 | 戦闘 | 画像 |", "|---|---|---|---|---|---|---|"], [], []
    detail = []
    for area in areas:
        rows = []
        for p in area["pokemon"]:
            mine = got.get((area["id"], p["name"]), {})
            other = 0 if "form" in p else sum(len(v) for (w, n), v in got.items() if n == p["name"] and w != area["id"])
            rows.append((p, len(mine), sum(mine.values()), other))
        names = {p["name"] for p in area["pokemon"]}
        strangers += [(area["name"], n, len(v)) for (w, n), v in got.items() if w == area["id"] and n not in names]
        done, some = sum(r[1] >= a.need for r in rows), sum(0 < r[1] < a.need for r in rows)
        lines.append(f"| {area['name']} | {done} | {some} | {len(rows) - done - some} | {len(rows)} | {sum(r[1] for r in rows)} | {sum(r[2] for r in rows)} |")
        detail += ["", f"## {area['name']}", "", "| ポケモン | 戦闘 | 画像 | ほか | 注意 |", "|---|---|---|---|---|"]
        for p, n, crops, other in sorted(rows, key=lambda r: (-r[1], r[0]["dexNo"])):
            note = [f"{p['game']}だけ"] if "game" in p else []
            note += ["エリアの整備が要る"] if p.get("needsUpgrade") else []
            note += ["出るかは未確認"] if len(p["sources"]) < 2 else []
            name = p["name"] + (f"（{p['form']}）" if "form" in p else "")
            detail.append(f"| {name} | {n} | {crops} | {other or ''} | {'、'.join(note)} |")
            if n < a.need:
                missing.append([area["name"], p["dexNo"], p["name"], p.get("form", ""), n, a.need - n, "、".join(note)])
    if strangers:
        detail += ["", "## 一覧にないのに見つかったポケモン", "", "名前の読みまちがいか、一覧の抜け。画像を見て確かめる。", ""]
        detail += [f"- {w}: {n}（{c} 回）" for w, n, c in strangers]
    os.makedirs(a.out, exist_ok=True)
    with open(os.path.join(a.out, "progress.md"), "w", encoding="utf-8") as f:
        f.write("\n".join(lines + detail) + "\n")
    with open(os.path.join(a.out, "missing.csv"), "w", encoding="utf-8-sig", newline="") as f:
        csv.writer(f).writerows([["area", "dexNo", "name", "form", "battles", "need", "note"], *missing])
    print("\n".join(lines[4:]))
    for w, n, c in strangers:
        print(f"一覧にない: {w} {n}（{c} 回）")


if __name__ == "__main__":
    main()
