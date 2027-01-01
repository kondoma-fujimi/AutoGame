"""
ポケモンデータベース（PokemonData/pokemon_db.json）を作り直すスクリプト。

データ元: PokeAPI の CSV（https://github.com/PokeAPI/pokeapi/tree/master/data/v2/csv）
  - 図鑑No.・日本語名・英語名・世代・タマゴグループなど
  - 出現ゲームタイトル: そのゲームで技データがある（= ゲーム内に存在する）か、
    そのゲームの地方図鑑に載っているポケモンを「出現する」とみなす

ドット絵はリポジトリに入れない（任天堂・ゲームフリークの素材のため）。
アプリが初回表示時に PokeAPI/sprites から %LOCALAPPDATA%\\AutoGame\\PokemonSprites へダウンロードする。

使い方:
    python build_pokemon_db.py            # GitHub から CSV を取得して生成
    python build_pokemon_db.py --csv-dir DIR   # 取得済みの CSV を使う
    python build_pokemon_db.py --csv-dir DIR --types-only   # 今の pokemon_db.json のタイプだけを入れ直す（pokemon_types.csv だけで足りる）

タイプは、ふつうの姿（pokemon_id が図鑑No. と同じもの）だけを入れる。アローラのすがたなどの別の姿は、タイプが違うことがある。
利用条件は PokemonData/PokeAPI-LICENSE.txt を参照。
"""
import argparse
import csv
import io
import json
import os
import sys
import urllib.request
from datetime import date

CSV_BASE = "https://raw.githubusercontent.com/PokeAPI/pokeapi/master/data/v2/csv/"
SPRITE_URL = "https://raw.githubusercontent.com/PokeAPI/sprites/master/sprites/pokemon/{dexNo}.png"

# type_id の順（1〜18）
TYPES = ["ノーマル", "かくとう", "ひこう", "どく", "じめん", "いわ", "むし", "ゴースト", "はがね",
         "ほのお", "みず", "くさ", "でんき", "エスパー", "こおり", "ドラゴン", "あく", "フェアリー"]

LANG_JA_HRKT = 1
LANG_JA = 11
LANG_EN = 9

# GameTitles/*.json の id ごとに、PokeAPI の version_group と pokedex の id を対応させる
GAMES = [
    {"id": "pokemon_sv", "name": "スカーレット・バイオレット",
     "versionGroups": ["scarlet-violet", "the-teal-mask", "the-indigo-disk"],
     "pokedexes": ["paldea", "kitakami", "blueberry"]},
    {"id": "pokemon_swsh", "name": "ソード・シールド",
     "versionGroups": ["sword-shield", "the-isle-of-armor", "the-crown-tundra"],
     "pokedexes": ["galar", "isle-of-armor", "crown-tundra"]},
    {"id": "pokemon_bdsp", "name": "ブリリアントダイヤモンド・シャイニングパール",
     "versionGroups": ["brilliant-diamond-shining-pearl"],
     "pokedexes": []},
    {"id": "pokemon_legends_arceus", "name": "Pokémon LEGENDS アルセウス",
     "versionGroups": ["legends-arceus"],
     "pokedexes": ["hisui"]},
    {"id": "pokemon_legends_za", "name": "Pokémon LEGENDS Z-A",
     "versionGroups": ["legends-za", "mega-dimension"],
     "pokedexes": ["lumiose-city", "hyperspace"]},
]


def read_csv(csv_dir, name):
    if csv_dir:
        with open(os.path.join(csv_dir, name + ".csv"), encoding="utf-8") as f:
            return list(csv.DictReader(f))
    with urllib.request.urlopen(CSV_BASE + name + ".csv") as response:
        return list(csv.DictReader(io.StringIO(response.read().decode("utf-8"))))


def read_types(csv_dir):
    """図鑑No. -> タイプ名（1 つ目、2 つ目の順）"""
    types = {}
    for row in sorted(read_csv(csv_dir, "pokemon_types"), key=lambda r: int(r["slot"])):
        types.setdefault(int(row["pokemon_id"]), []).append(TYPES[int(row["type_id"]) - 1])
    return types


def write_db(db, path):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(db, f, ensure_ascii=False, indent=1)
        f.write("\n")


def update_types(csv_dir, path):
    with open(path, encoding="utf-8") as f:
        db = json.load(f)
    types = read_types(csv_dir)
    entries = []
    for entry in db["pokemon"]:
        entry.pop("types", None)
        items = list(entry.items())
        at = [key for key, _ in items].index("eggGroups")
        entries.append(dict(items[:at] + [("types", types[entry["dexNo"]])] + items[at:]))
    db["pokemon"] = entries
    write_db(db, path)
    print(f"{len(entries)} 種にタイプを入れました: {path}", file=sys.stderr)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--csv-dir", help="取得済みの PokeAPI CSV があるフォルダー")
    default_out = os.path.join(os.path.dirname(os.path.abspath(__file__)),
                               "..", "..", "XAML", "AutoGameApprication", "PokemonData", "pokemon_db.json")
    parser.add_argument("--out", default=os.path.normpath(default_out))
    parser.add_argument("--types-only", action="store_true", help="今の pokemon_db.json のタイプだけを入れ直す")
    args = parser.parse_args()
    if args.types_only:
        update_types(args.csv_dir, args.out)
        return

    species = read_csv(args.csv_dir, "pokemon_species")
    names = read_csv(args.csv_dir, "pokemon_species_names")
    pokemon = read_csv(args.csv_dir, "pokemon")
    version_groups = {row["identifier"]: row["id"] for row in read_csv(args.csv_dir, "version_groups")}
    pokedexes = {row["identifier"]: row["id"] for row in read_csv(args.csv_dir, "pokedexes")}
    dex_numbers = read_csv(args.csv_dir, "pokemon_dex_numbers")
    egg_groups = read_csv(args.csv_dir, "pokemon_egg_groups")
    egg_group_names = {row["egg_group_id"]: row["name"]
                       for row in read_csv(args.csv_dir, "egg_group_prose")
                       if row["local_language_id"] == str(LANG_JA_HRKT)}

    name_by_lang = {}
    for row in names:
        name_by_lang[(row["pokemon_species_id"], int(row["local_language_id"]))] = row["name"]

    species_of_pokemon = {row["id"]: row["species_id"] for row in pokemon}

    # version_group_id -> そのゲームに存在する species_id の集合（技データの有無で判定）
    present = {}
    moves_rows = read_csv(args.csv_dir, "pokemon_moves")
    for row in moves_rows:
        species_id = species_of_pokemon.get(row["pokemon_id"])
        if species_id:
            present.setdefault(row["version_group_id"], set()).add(species_id)
    in_dex = {}
    for row in dex_numbers:
        in_dex.setdefault(row["pokedex_id"], set()).add(row["species_id"])

    game_species = {}
    for game in GAMES:
        ids = set()
        for vg in game["versionGroups"]:
            ids |= present.get(version_groups.get(vg, ""), set())
        for dex in game["pokedexes"]:
            ids |= in_dex.get(pokedexes.get(dex, ""), set())
        game_species[game["id"]] = ids
        print(f"{game['id']}: {len(ids)} 種", file=sys.stderr)

    types = read_types(args.csv_dir)
    eggs = {}
    for row in egg_groups:
        eggs.setdefault(row["species_id"], []).append(egg_group_names.get(row["egg_group_id"], row["egg_group_id"]))

    entries = []
    for row in sorted(species, key=lambda r: int(r["id"])):
        sid = row["id"]
        entries.append({
            "dexNo": int(sid),
            "name": name_by_lang.get((sid, LANG_JA_HRKT)) or name_by_lang.get((sid, LANG_JA)) or row["identifier"],
            "nameEn": name_by_lang.get((sid, LANG_EN), row["identifier"]),
            "identifier": row["identifier"],
            "generation": int(row["generation_id"]),
            "types": types.get(int(sid), []),
            "eggGroups": eggs.get(sid, []),
            "genderRate": int(row["gender_rate"]),
            "hatchCounter": int(row["hatch_counter"]) if row["hatch_counter"] else 0,
            "isBaby": row["is_baby"] == "1",
            "isLegendary": row["is_legendary"] == "1",
            "isMythical": row["is_mythical"] == "1",
            "games": [game["id"] for game in GAMES if sid in game_species[game["id"]]],
        })

    db = {
        "source": "PokeAPI (https://github.com/PokeAPI/pokeapi) data/v2/csv",
        "generatedAt": date.today().isoformat(),
        "spriteUrlTemplate": SPRITE_URL,
        "games": [{"id": g["id"], "name": g["name"]} for g in GAMES],
        "pokemon": entries,
    }
    write_db(db, args.out)
    print(f"{len(entries)} 種を書き出しました: {args.out}", file=sys.stderr)


if __name__ == "__main__":
    main()
