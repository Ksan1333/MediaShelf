"""写真の地図の地名の表（src/MediaShelf.Organizing/places.tsv.gz）を作る。

使うもの（https://download.geonames.org/export/dump/ 。CC BY 4.0。docs/third-party/place-names.md）:
  JP.zip・cities15000.zip・alternatenames/JP.zip（altJP.zip の名前で置く）・regions.tsv（国のコード <tab> 日本語の国名。Node の Intl.DisplayNames で作る）
使い方: python tools/places/build.py <置いたフォルダー>
1 行は「緯度 <tab> 経度 <tab> 広いほう（都道府県・国） <tab> 狭いほう（市区町村・都市）」。
"""
import collections, gzip, pathlib, re, sys, zipfile

sys.stdout.reconfigure(encoding="utf-8")
source = pathlib.Path(sys.argv[1])
target = pathlib.Path(__file__).resolve().parents[2] / "src/MediaShelf.Organizing/places.tsv.gz"


def rows(zip_name, name):
    with zipfile.ZipFile(source / zip_name) as z:
        for line in z.open(name):
            yield line.decode("utf-8").rstrip("\n").split("\t")


names = collections.defaultdict(list)
for f in rows("altJP.zip", "JP.txt"):
    if f[2] == "ja" and f[6:8] != ["1", "1"] and f[7] != "1":  # 昔の呼び名は使わない
        names[f[1]].append((f[4] != "1", f[3]))


def japanese(place, ends):
    """漢字のある名前を先に、次に「たつの市」のような、ひらがなと漢字の名前。"""
    found = [n for _, n in sorted(names[place], key=lambda n: n[0]) if re.search(ends + "$", n) and re.search("[一-龥]", n)]
    return found[0] if found else None


# 日本語の名前がまだ付いていない町村
missing = {"1848580": "山添村", "1851189": "田尻町", "11497694": "西区", "11497706": "会津美里町", "11497708": "松前町"}

areas = [f for f in rows("JP.zip", "JP.txt") if f[7] in ("ADM1", "ADM2", "ADM3")]
prefectures = {f[10]: japanese(f[0], "[都道府県]") for f in areas if f[7] == "ADM1"}
cities = {f[0]: japanese(f[0], "市") for f in areas if f[7] == "ADM2"}
out, left = [], []
for f in areas:
    if f[7] == "ADM1":
        continue
    name = japanese(f[0], "[市区町村]") or missing.get(f[0])
    if name is None:
        if not japanese(f[0], "[郡]") and not japanese(f[0], "(支庁|振興局)"):
            left.append((f[0], f[1], names[f[0]]))
        continue
    # 政令市の区は、市の名前にする（点が増える分、市の端でも合いやすい）
    parent = cities.get(f[11]) if f[7] == "ADM3" and name.endswith("区") else None
    out.append((float(f[4]), float(f[5]), prefectures[f[10]], parent or name))
japan = len(out)

regions = dict(line.split("\t") for line in (source / "regions.tsv").read_text(encoding="utf-8").splitlines())
for f in rows("cities15000.zip", "cities15000.txt"):
    if f[8] == "JP" or int(f[14] or 0) < 50000 and f[7] not in ("PPLC", "PPLA"):
        continue
    kana = [n for n in f[3].split(",") if re.fullmatch("[ァ-ヶー・＝]{2,}", n)]
    if f[8] in ("CN", "TW", "HK", "MO"):  # 漢字の名前があれば、そちらを使う
        kana = [n for n in f[3].split(",") if re.fullmatch("[一-龥]{2,5}", n)] or kana
    out.append((float(f[4]), float(f[5]), regions.get(f[8]) or f[8], kana[0] if kana else f[1]))

out.sort()
text = "".join(f"{lat:.4f}\t{lon:.4f}\t{area}\t{name}\n" for lat, lon, area, name in out)
target.write_bytes(gzip.compress(text.encode("utf-8"), 9, mtime=0))
print(f"日本 {japan}、ほか {len(out) - japan}、{target.stat().st_size:,} B。名前が分からず外した {len(left)}")
for item in left[:60]:
    print("  ", item)
kinds = collections.Counter(n[-1] for _, _, _, n in out if re.search("[市区町村]$", n))
print(kinds, "都道府県ごと", collections.Counter(a for _, _, a, _ in out if a in prefectures.values()).most_common()[-3:])
