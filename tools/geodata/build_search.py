"""
生成地名搜索索引 Assets/geo/search.bin.gz（「调整位置」里搜地名用，见 SmartPhoto.Core/Geo/PlaceSearch.cs）。

和 places.bin.gz（反向地理编码：坐标 → 地名）不同，这里是地名 → 坐标，每个地点要带好几个写法：
中文名、日文名（含假名读音）、英文名、GeoNames 的本地名和 ASCII 名。这样「松户」「松戸」「まつど」「Matsudo」都能搜到。

数据来源：GeoNames（https://www.geonames.org/），CC BY 4.0。
  cities1000.zip          人口 ≥ 1000 的地点
  alternateNamesV2.zip    带语言标记的别名

用法（两个 zip 不进仓库）：
  python -I tools/geodata/build_search.py <cities1000.zip> <alternateNamesV2.zip> Assets/geo/search.bin.gz

收哪些地点：人口 ≥ 5000，或者是行政中心（PPLC 首都、PPLA 省/都道府县政府、PPLA2 市町村/区/县城）；
不要街区（PPLX）和历史地点。按人口从大到小排，搜索结果就按这个顺序。

显示名和 places.bin.gz 用同一个规则（简体中文 > 日文 > 繁体中文 > 本地名），国家用两个字母的代码，
程序里按界面语言显示国家名。写法的归一（戸 / 户 / 戶、大小写、全角半角）在程序里做，这里只存原样的名字。

输出格式（gzip 压缩，小端）：
  int32 版本(=1)
  int32 地点数 N，然后 N 个：
    float32 纬度, float32 经度, 2 字节国家代码（ASCII）, uint8 名字数 K（≥ 1），
    K 个 .NET BinaryWriter 格式的字符串（7 位变长长度 + UTF-8）；第一个是显示名
"""
import gzip
import io
import os
import struct
import sys
import zipfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from build_places import (LANG_RANK, SEAT_FEATURES, SKIP_FEATURES, TRADITIONAL_RANK, TRADITIONAL_TAGS,   # noqa: E402
                          looks_traditional, write_string)

MIN_POPULATION = 5000
MAX_NAMES = 24


def search_lang(lang):
    return lang == 'en' or lang.startswith('zh') or lang.startswith('ja')


def read_cities(path):
    places = {}   # geonameid -> dict
    with zipfile.ZipFile(path) as z:
        with z.open('cities1000.txt') as f:
            for line in io.TextIOWrapper(f, encoding='utf-8'):
                c = line.rstrip('\n').split('\t')
                feature = c[7]
                if feature in SKIP_FEATURES:
                    continue
                pop = int(c[14] or 0)
                if pop < MIN_POPULATION and feature not in SEAT_FEATURES:
                    continue
                places[int(c[0])] = {
                    'lat': float(c[4]), 'lon': float(c[5]), 'name': c[1], 'ascii': c[2],
                    'cc': (c[8] or 'ZZ')[:2].upper(), 'pop': pop, 'seat': feature in SEAT_FEATURES,
                }
    return places


def read_alternates(path, wanted):
    """geonameid -> (显示用的中日文名或 None, 搜索用的名字列表)。"""
    candidates, traditional, keys = {}, {}, {}
    with zipfile.ZipFile(path) as z:
        with z.open('alternateNamesV2.txt') as f:
            for line in io.TextIOWrapper(f, encoding='utf-8'):
                c = line.rstrip('\n').split('\t')
                if len(c) < 8:
                    continue
                lang = c[2]
                if not search_lang(lang):
                    continue
                gid = int(c[1])
                if gid not in wanted:
                    continue
                name = c[3].strip()
                colloquial, historic = c[6] == '1', c[7] == '1'
                if not name or colloquial or historic:
                    continue
                keys.setdefault(gid, []).append(name)
                # 显示名：和 build_places.read_names 一样的规则
                if lang in TRADITIONAL_TAGS:
                    traditional.setdefault(gid, set()).add(name)
                    continue
                rank = LANG_RANK.get(lang)
                if rank is None:
                    continue
                preferred, short = c[4] == '1', c[5] == '1'
                candidates.setdefault(gid, []).append(((rank, 0 if preferred else 1, 1 if short else 0), lang, name))

    display = {}
    for gid, cands in candidates.items():
        trad = traditional.get(gid, set())
        ranked = []
        for key, lang, name in cands:
            if lang == 'zh' and (name in trad or looks_traditional(name)):
                key = (TRADITIONAL_RANK,) + key[1:]
            ranked.append((key, name))
        display[gid] = min(ranked)[1]
    for gid, names in traditional.items():
        display.setdefault(gid, sorted(names)[0])
    return display, keys


def main(cities_zip, alt_zip, out_path):
    places = read_cities(cities_zip)
    display, keys = read_alternates(alt_zip, places)
    order = sorted(places, key=lambda g: (-places[g]['pop'], g))

    buf = io.BytesIO()
    buf.write(struct.pack('<ii', 1, len(order)))
    total_names = 0
    for gid in order:
        p = places[gid]
        first = display.get(gid, p['name'])
        names, seen = [], set()
        for n in [first, p['name'], p['ascii']] + keys.get(gid, []):
            k = n.casefold()
            if n and k not in seen and len(names) < MAX_NAMES:
                seen.add(k)
                names.append(n)
        total_names += len(names)
        buf.write(struct.pack('<ff', p['lat'], p['lon']))
        buf.write(p['cc'].encode('ascii'))
        buf.write(struct.pack('<B', len(names)))
        for n in names:
            write_string(buf, n)
    with gzip.open(out_path, 'wb', compresslevel=9) as f:
        f.write(buf.getvalue())
    print(f'{len(order)} places, {total_names} names, {os.path.getsize(out_path) / 1e6:.2f} MB -> {out_path}')


if __name__ == '__main__':
    if len(sys.argv) != 4:
        sys.exit(__doc__)
    main(*sys.argv[1:])
