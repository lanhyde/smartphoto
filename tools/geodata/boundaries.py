"""
行政区的边界（docs/design/place-boundaries.md）：读原始数据、简化、写 Assets/geo/boundaries.bin.gz、判断点在哪个行政区里。
build_places.py 调用这里，同一次运行里给每个地点算出所在的行政区。

数据来源：
  日本：国土数値情報「行政区域」（N03）2026 年版，国土交通省，CC BY 4.0（政府标准利用规约）。
        出典：国土交通省国土数値情報ダウンロードサイト（https://nlftp.mlit.go.jp/ksj/gml/datalist/KsjTmplt-N03-2026.html），
        经过加工：简化到约 50 m、政令指定都市的区合成市。
        用压缩包里的 shapefile（N03-20260101.shp / .dbf，UTF-8）。
  中国：geoBoundaries gbOpen CHN ADM2（区县级），ODC PDDL 1.0。

分区：日本按「都道府县 + 市区町村（N03_004）」，政令市的区（N03_005）合成一个市，东京 23 区各是一个；中国每个区县一个。

输出格式（gzip 压缩，小端）：
  int32 版本(=1)
  int32 行政区数 R，然后 R 个：
    uint16 环数 K，K 个环：int32 点数 P，P 个点（经度、纬度各一个变长整数：1e-5 度为单位、和上一个点的差、zigzag 编码；
    每个环的第一个点和 0 比）
  判断时所有环一起按奇偶规则（多块的、有洞的都对）。
"""
import io
import json
import math
import struct
import zipfile

JP_TOLERANCE = 0.0005   # 约 50 m
CN_TOLERANCE = 0.0      # 原始数据本身就很粗（约 1 km），不再简化
SCALE = 1e5


class Region:
    def __init__(self, country, prefecture, name):
        self.country = country          # 'JP' / 'CN'
        self.prefecture = prefecture    # 日本：都道府县名（N03_001）；中国：空
        self.name = name                # 日本：市区町村名（N03_004）；中国：geoBoundaries 的拼音名
        self.rings = []
        self.bbox = None

    @property
    def is_tokyo_ward(self):
        return self.country == 'JP' and self.prefecture == '東京都' and self.name.endswith('区')


def simplify(ring, tol):
    """Douglas-Peucker；首尾保留，少于 4 个点的环原样。"""
    if tol <= 0 or len(ring) <= 4:
        return ring
    keep = [False] * len(ring)
    keep[0] = keep[-1] = True
    stack = [(0, len(ring) - 1)]
    while stack:
        a, b = stack.pop()
        ax, ay = ring[a]
        bx, by = ring[b]
        dx, dy = bx - ax, by - ay
        l2 = dx * dx + dy * dy
        best, bi = -1.0, -1
        for i in range(a + 1, b):
            px, py = ring[i]
            if l2 == 0:
                d = (px - ax) ** 2 + (py - ay) ** 2
            else:
                t = max(0.0, min(1.0, ((px - ax) * dx + (py - ay) * dy) / l2))
                d = (px - ax - t * dx) ** 2 + (py - ay - t * dy) ** 2
            if d > best:
                best, bi = d, i
        if bi >= 0 and best > tol * tol:
            keep[bi] = True
            stack.append((a, bi))
            stack.append((bi, b))
    out = [p for p, k in zip(ring, keep) if k]
    if len(out) >= 4:
        return out
    # 小岛简化完不到 4 个点：留四个点的近似（原样留着的话几百个点的小岛加起来比本土还多）
    n = len(ring)
    return [ring[0], ring[n // 3], ring[2 * n // 3], ring[-1]]


def _dbf_records(z, name):
    with z.open(name) as f:
        h = f.read(32)
        n, hl, rl = struct.unpack('<IHH', h[4:12])
        rest = f.read(hl - 32)
        fields, i = [], 0
        while rest[i] != 0x0D:
            fields.append((rest[i:i + 11].split(b'\0')[0].decode(), rest[i + 16]))
            i += 32
        for _ in range(n):
            r = f.read(rl)
            pos, rec = 1, {}
            for fn, ln in fields:
                rec[fn] = r[pos:pos + ln].decode('utf-8', 'replace').strip()
                pos += ln
            yield rec


def _shp_polygons(z, name):
    with z.open(name) as f:
        f.read(100)
        while True:
            h = f.read(8)
            if len(h) < 8:
                return
            _, clen = struct.unpack('>ii', h)
            body = f.read(clen * 2)
            if struct.unpack('<i', body[:4])[0] == 0:
                yield []
                continue
            nparts, npts = struct.unpack('<ii', body[36:44])
            parts = list(struct.unpack(f'<{nparts}i', body[44:44 + 4 * nparts])) + [npts]
            off = 44 + 4 * nparts
            pts = struct.unpack(f'<{2 * npts}d', body[off:off + 16 * npts])
            xy = list(zip(pts[0::2], pts[1::2]))
            yield [xy[parts[k]:parts[k + 1]] for k in range(nparts)]


def read_n03(zip_path, shp='N03-20260101'):
    regions, index = [], {}
    with zipfile.ZipFile(zip_path) as z:
        for rec, rings in zip(_dbf_records(z, shp + '.dbf'), _shp_polygons(z, shp + '.shp')):
            if not rec['N03_004'] or not rings:
                continue   # 所属未定地
            key = (rec['N03_001'], rec['N03_004'])
            if key not in index:
                index[key] = len(regions)
                regions.append(Region('JP', key[0], key[1]))
            regions[index[key]].rings.extend(simplify(r, JP_TOLERANCE) for r in rings)
    return regions


def read_geoboundaries(geojson_path, country):
    with open(geojson_path, encoding='utf-8') as f:
        d = json.load(f)
    regions = []
    for feat in d['features']:
        g = feat['geometry']
        polys = [g['coordinates']] if g['type'] == 'Polygon' else g['coordinates']
        reg = Region(country, '', str(feat['properties'].get('shapeName') or ''))
        reg.rings = [simplify([tuple(p[:2]) for p in ring], CN_TOLERANCE) for poly in polys for ring in poly]
        regions.append(reg)
    return regions


def write(regions, out):
    buf = io.BytesIO()

    def varint(v):
        v = (v << 1) ^ (v >> 63)
        while v >= 0x80:
            buf.write(bytes([(v & 0x7F) | 0x80]))
            v >>= 7
        buf.write(bytes([v]))

    buf.write(struct.pack('<ii', 1, len(regions)))
    points = 0
    for reg in regions:
        buf.write(struct.pack('<H', len(reg.rings)))
        for ring in reg.rings:
            buf.write(struct.pack('<i', len(ring)))
            px = py = 0
            for x, y in ring:
                ix, iy = round(x * SCALE), round(y * SCALE)
                varint(ix - px)
                varint(iy - py)
                px, py = ix, iy
            points += len(ring)
    import gzip
    with gzip.open(out, 'wb', compresslevel=9) as f:
        f.write(buf.getvalue())
    return points


def _inside(rings, x, y):
    c = False
    for r in rings:
        j = len(r) - 1
        for i in range(len(r)):
            xi, yi = r[i]
            xj, yj = r[j]
            if (yi > y) != (yj > y) and x < (xj - xi) * (y - yi) / (yj - yi) + xi:
                c = not c
            j = i
    return c


class Locator:
    """点 → 行政区下标（0.1° 格子 + 外框，再按奇偶规则）。坐标按写进文件后的精度（1e-5°）判断，和应用里一致。"""
    CELL = 0.1

    def __init__(self, regions):
        self.regions = regions
        self.grid = {}
        self.rings = []
        for ri, reg in enumerate(regions):
            rings = [[(round(x * SCALE) / SCALE, round(y * SCALE) / SCALE) for x, y in r] for r in reg.rings]
            self.rings.append(rings)
            xs = [p[0] for r in rings for p in r]
            ys = [p[1] for r in rings for p in r]
            reg.bbox = (min(xs), min(ys), max(xs), max(ys))
            x0, y0, x1, y1 = reg.bbox
            for gx in range(math.floor(x0 / self.CELL), math.floor(x1 / self.CELL) + 1):
                for gy in range(math.floor(y0 / self.CELL), math.floor(y1 / self.CELL) + 1):
                    self.grid.setdefault((gx, gy), []).append(ri)

    def region_of(self, lon, lat):
        for ri in self.grid.get((math.floor(lon / self.CELL), math.floor(lat / self.CELL)), ()):
            x0, y0, x1, y1 = self.regions[ri].bbox
            if x0 <= lon <= x1 and y0 <= lat <= y1 and _inside(self.rings[ri], lon, lat):
                return ri
        return -1
