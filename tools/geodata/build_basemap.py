"""
生成地图的简易底图数据 Assets/map/basemap/*.json（不联网时显示，见 docs/design/map.md 3.1 和 Assets/map/map.js）。

数据来源：
  Natural Earth 1:1000 万（https://www.naturalearthdata.com/，公有领域）：
    ne_10m_land.geojson                          陆地（海岸线就是它的轮廓）
    ne_10m_lakes.geojson                         湖泊
    ne_10m_admin_0_boundary_lines_land.geojson   国界
    ne_10m_admin_1_states_provinces_lines.geojson 省界（日本的都道府县、中国的省都在里面）
  GeoNames cities1000.zip（https://www.geonames.org/，CC BY 4.0）：城市的人口，决定远看时显示哪些城市
  Assets/geo/places.bin.gz：已经选好的中日文地名（见 build_places.py），城市名直接用它，不用再下载 200 MB 的别名表

用法（输入文件不进仓库）：
  python -I tools/geodata/build_basemap.py <放 4 个 ne_10m_*.geojson 的文件夹> <cities1000.zip> Assets/geo/places.bin.gz Assets/map/basemap

体积：线条用 Douglas-Peucker 简化（容差 1–1.5 公里），坐标保留 2 位小数（约 1 公里），去掉所有属性，
外接框小于 0.05 度的小岛、小湖不要。原始约 38 MB。

城市（places.json）：人口 ≥ 5 万，或者是首都、省会，带一个「从第几级缩放开始显示」：
  人口 ≥ 300 万：2 级起；≥ 100 万：4 级；≥ 30 万：5 级；≥ 10 万：6 级；≥ 3 万：7 级；其余：8 级。
同一级里人口多的先显示（MapLibre 的 symbol-sort-key）。
中日的城市如果 places.bin 里的名字没有汉字（假名读音、罗马字），从 cities1000 的别名里挑汉字写法。
"""
import gzip
import io
import json
import os
import re
import struct
import sys
import zipfile

DIGITS = 2           # 约 1 公里
# 每个图层的简化容差（度）：简易地图只看到城市一级，1–1.5 公里足够
TOLERANCE = {'land': 0.01, 'lakes': 0.01, 'borders': 0.01, 'provinces': 0.015}
MIN_RING = 0.05      # 外接框小于这个（度）的小岛、小湖不要
MIN_POPULATION = 50_000


def simplify(points, tol):
    """Douglas-Peucker（非递归）。points 是 [[x, y], ...]。"""
    if len(points) < 3:
        return points
    keep = [False] * len(points)
    keep[0] = keep[-1] = True
    stack = [(0, len(points) - 1)]
    while stack:
        a, b = stack.pop()
        ax, ay = points[a]
        bx, by = points[b]
        dx, dy = bx - ax, by - ay
        norm = dx * dx + dy * dy
        best, idx = -1.0, -1
        for i in range(a + 1, b):
            px, py = points[i]
            if norm == 0:
                d = (px - ax) ** 2 + (py - ay) ** 2
            else:
                t = ((px - ax) * dx + (py - ay) * dy) / norm
                t = max(0.0, min(1.0, t))
                d = (px - ax - t * dx) ** 2 + (py - ay - t * dy) ** 2
            if d > best:
                best, idx = d, i
        if idx >= 0 and best > tol * tol:
            keep[idx] = True
            stack.append((a, idx))
            stack.append((idx, b))
    return [p for p, k in zip(points, keep) if k]


def clean(points, ring, tol):
    if ring:
        xs = [p[0] for p in points]; ys = [p[1] for p in points]
        if max(xs) - min(xs) < MIN_RING and max(ys) - min(ys) < MIN_RING:
            return None
    out = []
    for x, y in simplify(points, tol):
        p = [round(x, DIGITS), round(y, DIGITS)]
        if not out or out[-1] != p:
            out.append(p)
    if ring:
        if out and out[0] != out[-1]:
            out.append(out[0])
        return out if len(out) >= 4 else None
    return out if len(out) >= 2 else None


def convert(src, dst, tol):
    with open(src, encoding='utf-8') as f:
        data = json.load(f)
    feats = []
    for feat in data['features']:
        g = feat.get('geometry')
        if not g:
            continue
        t, c = g['type'], g['coordinates']
        if t == 'LineString':
            parts = [clean(c, False, tol)]
            geom = [p for p in parts if p]
            if geom:
                feats.append({'type': 'Feature', 'properties': {}, 'geometry': {'type': 'MultiLineString', 'coordinates': geom}})
        elif t == 'MultiLineString':
            geom = [p for p in (clean(l, False, tol) for l in c) if p]
            if geom:
                feats.append({'type': 'Feature', 'properties': {}, 'geometry': {'type': 'MultiLineString', 'coordinates': geom}})
        elif t in ('Polygon', 'MultiPolygon'):
            polys = [c] if t == 'Polygon' else c
            out = []
            for poly in polys:
                rings = [clean(r, True, tol) for r in poly]
                if rings[0]:
                    out.append([r for r in rings if r])
            if out:
                feats.append({'type': 'Feature', 'properties': {}, 'geometry': {'type': 'MultiPolygon', 'coordinates': out}})
    with open(dst, 'w', encoding='utf-8') as f:
        json.dump({'type': 'FeatureCollection', 'features': feats}, f, separators=(',', ':'), ensure_ascii=False)
    return os.path.getsize(src), os.path.getsize(dst)


def read_places(path):
    """places.bin.gz → {(float32 纬度, float32 经度): 显示名}（格式见 build_places.py）。"""
    with gzip.open(path, 'rb') as f:
        b = f.read()
    r = io.BytesIO(b)
    version, n = struct.unpack('<ii', r.read(8))
    assert version in (2, 3, 4), version
    row = {2: '<ffiB', 3: '<ffiBiiii', 4: '<ffiBiiiii'}[version]   # 版本 3 多四个写法组下标，版本 4 再多一个行政区下标
    size = struct.calcsize(row)
    rows = [struct.unpack(row, r.read(size))[:4] for _ in range(n)]
    (m,) = struct.unpack('<i', r.read(4))
    names = []
    for _ in range(m):
        length, shift = 0, 0
        while True:
            byte = r.read(1)[0]
            length |= (byte & 0x7F) << shift
            shift += 7
            if byte < 0x80:
                break
        names.append(r.read(length).decode('utf-8'))
    return {(lat, lon): names[idx] for lat, lon, idx, _ in rows}


def f32(x):
    return struct.unpack('<f', struct.pack('<f', x))[0]


def min_zoom(pop):
    for limit, z in ((3_000_000, 2), (1_000_000, 4), (300_000, 5), (100_000, 6), (30_000, 7)):
        if pop >= limit:
            return z
    return 8


HAN = re.compile(r'[\u4e00-\u9fff]')
CJK_ONLY = re.compile(r'^[\u3040-\u30ff\u4e00-\u9fff\u3005]+$')
HAN_COUNTRIES = {'JP', 'CN', 'TW', 'HK', 'MO'}


def han_name(alternates):
    """别名里的汉字写法：只含汉字 / 假名、至少一个汉字；有「市」结尾的优先（广岛 → 広島市）。"""
    cands = [a for a in alternates.split(',') if CJK_ONLY.match(a) and HAN.search(a)]
    for a in cands:
        if a.endswith('市'):
            return a
    return cands[0] if cands else None


def build_cities(cities_zip, places_bin, dst):
    names = read_places(places_bin)
    feats = []
    with zipfile.ZipFile(cities_zip) as z:
        with z.open('cities1000.txt') as f:
            for line in io.TextIOWrapper(f, encoding='utf-8'):
                c = line.rstrip('\n').split('\t')
                lat, lon, fcode, pop = float(c[4]), float(c[5]), c[7], int(c[14] or 0)
                seat = fcode in ('PPLC', 'PPLA')   # 首都、省会（都道府县厅所在地）
                if pop < MIN_POPULATION and not seat:
                    continue
                name = names.get((f32(lat), f32(lon)))
                if not name:
                    continue   # build_places.py 去掉的街区、历史地点
                # 中日的城市显示成了假名读音或罗马字（にいがた、Hiroshima-shi）：地图上改用汉字写法
                if c[8] in HAN_COUNTRIES and not HAN.search(name):
                    name = han_name(c[3]) or name
                feats.append({'type': 'Feature',
                              'geometry': {'type': 'Point', 'coordinates': [round(lon, 3), round(lat, 3)]},
                              'properties': {'n': name, 'z': min_zoom(pop) if pop else 8, 'p': pop}})
    feats.sort(key=lambda f: -f['properties']['p'])
    with open(dst, 'w', encoding='utf-8') as f:
        json.dump({'type': 'FeatureCollection', 'features': feats}, f, separators=(',', ':'), ensure_ascii=False)
    return len(feats), os.path.getsize(dst)


def main():
    ne_dir, cities_zip, places_bin, out = sys.argv[1:5]
    os.makedirs(out, exist_ok=True)
    for src, dst in (('ne_10m_land', 'land'), ('ne_10m_lakes', 'lakes'),
                     ('ne_10m_admin_0_boundary_lines_land', 'borders'),
                     ('ne_10m_admin_1_states_provinces_lines', 'provinces')):
        a, b = convert(os.path.join(ne_dir, src + '.geojson'), os.path.join(out, dst + '.json'), TOLERANCE[dst])
        print(f'{dst}: {a / 1e6:.1f} MB -> {b / 1e6:.2f} MB')
    n, size = build_cities(cities_zip, places_bin, os.path.join(out, 'places.json'))
    print(f'places: {n} 个城市, {size / 1e6:.2f} MB')


if __name__ == '__main__':
    main()
