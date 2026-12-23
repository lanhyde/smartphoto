"""
生成应用内置的离线地名数据 Assets/geo/places.bin.gz（反向地理编码用，见 SmartPhoto.Core/Geo/PlaceGeocoder.cs）。

数据来源：GeoNames（https://www.geonames.org/），CC BY 4.0，需要署名（设置 › 诊断 里有）。
  cities1000.zip          人口 ≥ 1000 的地点（坐标 + 本地名）
  alternateNamesV2.zip    带语言标记的别名，用来取中文 / 日文名和搜索用的各种写法
  admin1CodesASCII.txt    一级行政区（都道府县 / 省 / 州）的编号 → 名字、geonameid
  admin2Codes.txt         二级行政区（郡 / 地级市）的编号 → 名字、geonameid
  countryInfo.txt         国家代码 → 名字、geonameid

  N03-20260101_GML.zip    日本的市区町村边界（国土数値情報，见 boundaries.py）
  geoBoundaries-CHN-ADM2.geojson  中国的区县边界

用法（这几个文件不进仓库，下载到任意目录）：
  python -I tools/geodata/build_places.py <cities1000.zip> <alternateNamesV2.zip> <admin1CodesASCII.txt> \
      <admin2Codes.txt> <countryInfo.txt> Assets/geo/places.bin.gz \
      [<N03-20260101_GML.zip> <geoBoundaries-CHN-ADM2.geojson> Assets/geo/boundaries.bin.gz]
给了边界数据时输出版本 5，同时写 boundaries.bin.gz；不给时输出版本 3。

只要城镇一级的地点：去掉 PPLX（城市里的街区，如东京的「上野」「押上」）和历史 / 废弃地点。
行政中心（PPLC 首都、PPLA 省/都道府县政府、PPLA2 市町村/区/县城）带一个标记，查询时优先用它们，
这样照片显示「松户市」「葛饰区」「上海」，而不是「小菅」这种街区级的小地名。

每个地点只存一个显示名：简体中文 > 日文 > 繁体中文 > GeoNames 的本地名。
GeoNames 的 zh 标记简繁混用：和这个地点的 zh-TW / zh-Hant / zh-HK 名相同、或含繁体专用字的 zh 名当作繁体。
同一种语言里先看「首选」「全称 / 简称」标记，再按字符排；日本的地点只用假名写的名字排在有汉字的后面
（不然「うつのみや」会排在「宇都宮」前面）。
日本的行政中心如果是以市町村名开头的街区（GeoNames 把市川市的行政中心放在「市川南」，日文名里还有个错的「川」），
又没有市町村本身的名字，显示名改用它所在的市町村（N03 的名字，市川市）。只在给了边界数据时做。

搜索用的写法（docs/design/place-names.md）：每个地点带四个「写法组」：它自己、二级行政区、一级行政区、国家。
每组是这个地方的各种写法（中文简繁、日文含假名、英文、不标语言的、本地名、ASCII 名；去掉标了「历史」的），
很多地点共用上级的组，组和字符串都只存一次。

按行政区边界定地名（版本 4，docs/design/place-boundaries.md）：
  每个地点记下它落在哪个行政区里（boundaries.bin.gz 的下标）。每个行政区可以有一个「代表地点」，照片落在这个行政区里
  就直接用它：
    · 日本的市区町村里没有行政中心时，代表地点是新加的「行政区地点」：名字用 GeoNames 二级行政区的名字（按都道府县 +
      日文名对得上时），对不上就用 N03 的名字（台東区）；写法组是这个市区町村的各种写法，上级是都道府县和日本。
      这种地点只代表行政区，不参加「最近的地点」（标记 2）。
    · 东京 23 区一律用区名：区里有 PPLA2（区役所）就用它，没有就用行政区地点（新宿区里只有东京的 PPLC）。
  其余行政区（有行政中心的日本市町村、中国的区县）没有代表地点：在同一个行政区的地点里取最近的行政中心。

按界面语言显示（版本 5，docs/design/place-name-languages.md）：
  每个地点再带一个罗马字名和 10 种界面语言（简中以外）的名字，只存和基准不同的。没有这种语言的名字时：
    繁中：GeoNames 的繁体名 > 显示名用 Windows 转成繁体（LCMapStringEx）
    日语：日文名 > 显示名
    英语：英文名 > 罗马字名 > 显示名
    韩、法、西、意、德、俄、越：这种语言的名字 > 英文名 > 罗马字名 > 显示名
  罗马字名：GeoNames 的本地名是拉丁字母时用本地名，不是的话（汉字、西里尔字母……）用 ASCII 名；只按 N03 边界加的日本「行政区地点」
  用 GeoNames 二级行政区的 ASCII 名，没有时用 Windows 的日语读音转成罗马字（romaji.py）。
  搜索用的写法组也加上韩、法、西、意、德、俄、越的写法和罗马字名。

输出格式（gzip 压缩，小端）：
  int32 版本(=3 或 5)
  int32 地点数 N，然后 N 个：
    float32 纬度, float32 经度, int32 显示名下标, uint8 标记（1 = 行政中心，2 = 只代表行政区）,
    int32 × 4 写法组下标：自己、二级行政区、一级行政区、国家（没有为 -1）,
    （版本 4 起）int32 所在的行政区下标（不在任何边界里为 -1）
  int32 字符串数 M，然后 M 个 .NET BinaryWriter 格式的字符串（7 位变长长度 + UTF-8）
  int32 写法组数 G，然后 G 个：uint16 个数 K，K 个 int32 字符串下标
  （版本 4）int32 行政区数 R，然后 R 个 int32 代表地点的下标（没有为 -1）
  （版本 5）N 个 int32：罗马字名的字符串下标（和显示名一样时为 -1）
    int32 语言数 L，然后 L 个：语言名（字符串）、int32 条数 C、C 个 (int32 地点下标和上一条的差, int32 字符串下标)
    —— 这种语言里和基准不同的名字；繁中、日语的基准是显示名，其余的基准是罗马字名（没有时是显示名）
"""
import gzip
import io
import struct
import sys
import zipfile

# 语言优先级：数字越小越优先（zh 名如果其实是繁体，会降到 TRADITIONAL_RANK）
# 搜索用的写法：中文、日文以外再取这些语言（'' = 不标语言的）
ALIAS_LANGS = {'en', '', 'ko', 'fr', 'es', 'it', 'de', 'ru', 'vi'}
# 界面语言（简中用显示名，不在这里）
UI_LANGS = ['zh-Hant', 'ja', 'en', 'ko', 'fr', 'es', 'it', 'de', 'ru', 'vi']
UI_LANG_TAGS = {'en': 'en', 'ja': 'ja', 'ko': 'ko', 'fr': 'fr', 'es': 'es', 'it': 'it', 'de': 'de', 'ru': 'ru', 'vi': 'vi',
                'zh-TW': 'zh-Hant', 'zh-Hant': 'zh-Hant', 'zh-HK': 'zh-Hant'}
LCMAP_TRADITIONAL_CHINESE = 0x04000000

LANG_RANK = {'zh-CN': 0, 'zh-Hans': 1, 'zh': 2, 'zh-SG': 3, 'ja': 10}
TRADITIONAL_TAGS = {'zh-TW', 'zh-Hant', 'zh-HK', 'zh-MO'}
TRADITIONAL_RANK = 20

# 去掉的地点类型：街区、历史地点、废弃地点、被毁地点
SKIP_FEATURES = {'PPLX', 'PPLH', 'PPLQ', 'PPLW', 'PPLCH'}
# 行政中心：查询时优先
SEAT_FEATURES = {'PPLC', 'PPLA', 'PPLA2'}

# 地名里常见的繁体专用字（简体和日文汉字都不这么写）。zh 名里出现它们就当繁体，排在日文后面。
TRADITIONAL_CHARS = set('戶區縣鄉鎮臺灣門廣嶺橋澤濱灘莊龍興豐陽雲寧萬華開關會營寶齊蘇蘭樂國黃鳳鐵錦隴陳葉鄭劉楊張趙漢圓遼遠運達邊雙雞靈頭風飛館馬驛鹽麥齒龜義東島崗灣淺')


def looks_traditional(name):
    return any(ch in TRADITIONAL_CHARS for ch in name)


def has_cjk(name):
    return any('\u3040' <= ch <= '\u30ff' or '\u3400' <= ch <= '\u9fff' or '\uf900' <= ch <= '\ufaff'
               or '\uac00' <= ch <= '\ud7af' for ch in name)


_traditional = {}


def to_traditional(s):
    """简体 → 繁体（Windows 的 LCMapStringEx）。日文汉字（渋、戸）Windows 不转，照旧。"""
    if s not in _traditional:
        import ctypes
        buf = ctypes.create_unicode_buffer(len(s) * 2 + 8)
        n = ctypes.windll.kernel32.LCMapStringEx('zh-TW', LCMAP_TRADITIONAL_CHINESE, s, len(s), buf, len(buf), None, None, None)
        _traditional[s] = buf.value[:n] if n > 0 else s
    return _traditional[s]


def is_latin(name):
    """只有拉丁字母（含带重音的、越南语的）、数字和标点。"""
    return all(ch < '\u0250' or '\u1e00' <= ch <= '\u1eff' for ch in name)


def kana_only(name):
    return all('\u3040' <= ch <= '\u30ff' for ch in name)   # 平假名、片假名


def read_cities(path, codes=None):
    """geonameid -> (lat, lon, 本地名, 是否行政中心)。给了 codes 时顺便填 geonameid -> (ASCII 名, 国家, 一级编号, 二级编号)。"""
    places = {}
    with zipfile.ZipFile(path) as z:
        with z.open('cities1000.txt') as f:
            for line in io.TextIOWrapper(f, encoding='utf-8'):
                c = line.rstrip('\n').split('\t')
                if c[7] in SKIP_FEATURES:
                    continue
                places[int(c[0])] = (float(c[4]), float(c[5]), c[1], c[7] in SEAT_FEATURES)
                if codes is not None:
                    codes[int(c[0])] = (c[2], c[8], c[10], c[11], c[7])
    return places


def read_admin(admin1_path, admin2_path, country_path):
    """编号 → (geonameid, 名字, ASCII 名)：一级 'JP.40'、二级 'JP.40.13122'、国家 'JP'。"""
    admin = {}
    for path in (admin1_path, admin2_path):
        with open(path, encoding='utf-8') as f:
            for line in f:
                c = line.rstrip('\n').split('\t')
                if len(c) >= 4 and c[3]:
                    admin[c[0]] = (int(c[3]), c[1], c[2])
    with open(country_path, encoding='utf-8') as f:
        for line in f:
            if line.startswith('#'):
                continue
            c = line.rstrip('\n').split('\t')
            if len(c) >= 17 and c[16]:
                admin[c[0]] = (int(c[16]), c[4], c[4])
    return admin


def read_aliases(path, wanted):
    """geonameid -> 搜索用的写法集合：中文、日文和 ALIAS_LANGS 的别名，去掉标了「历史」的。"""
    aliases = {}
    with zipfile.ZipFile(path) as z:
        with z.open('alternateNamesV2.txt') as f:
            for line in io.TextIOWrapper(f, encoding='utf-8'):
                c = line.rstrip('\n').split('\t')
                if len(c) < 8:
                    continue
                lang = c[2]
                if not (lang.startswith('zh') or lang.startswith('ja') or lang in ALIAS_LANGS) or c[7] == '1':
                    continue
                gid = int(c[1])
                if gid not in wanted:
                    continue
                name = c[3].strip()
                if name:
                    aliases.setdefault(gid, set()).add(name)
    return aliases


def read_names(path, wanted, japan=frozenset()):
    """geonameid -> 最好的中文 / 日文名。只看 wanted 里的地点，跳过俗称和旧称。japan 里的地点只有假名的名字往后排。"""
    candidates = {}    # geonameid -> [(排序键, 语言, 名字)]
    traditional = {}   # geonameid -> 繁体名集合
    with zipfile.ZipFile(path) as z:
        with z.open('alternateNamesV2.txt') as f:
            for line in io.TextIOWrapper(f, encoding='utf-8'):
                c = line.rstrip('\n').split('\t')
                if len(c) < 8:
                    continue
                lang = c[2]
                rank = LANG_RANK.get(lang)
                if rank is None and lang not in TRADITIONAL_TAGS:
                    continue
                gid = int(c[1])
                if gid not in wanted:
                    continue
                if lang in TRADITIONAL_TAGS:
                    traditional.setdefault(gid, set()).add(c[3].strip())
                    continue
                preferred, short, colloquial, historic = c[4] == '1', c[5] == '1', c[6] == '1', c[7] == '1'
                if colloquial or historic:
                    continue
                # 同一语言里：标了「首选」的优先；全称（松户市）优先于简称（松户）；日本的地点有汉字的优先于只有假名的
                name = c[3].strip()
                key = (rank, 0 if preferred else 1, 1 if short else 0, 1 if gid in japan and kana_only(name) else 0)
                if name:
                    candidates.setdefault(gid, []).append((key, lang, name))

    result = {}
    for gid, cands in candidates.items():
        trad = traditional.get(gid, set())
        ranked = []
        for key, lang, name in cands:
            if lang == 'zh' and (name in trad or looks_traditional(name)):
                key = (TRADITIONAL_RANK,) + key[1:]
            ranked.append((key, name))
        result[gid] = min(ranked)[1]
    # 只有繁体名的地点也用繁体（总比罗马字好认）
    for gid, names in traditional.items():
        if gid not in result:
            result[gid] = sorted(names)[0]
    return result


def read_ui_names(path, wanted):
    """geonameid -> {界面语言: 名字}。同一种语言里：首选 > 全称 > 简称，zh-TW 优先于 zh-Hant / zh-HK；去掉俗称、旧称。"""
    best = {}
    with zipfile.ZipFile(path) as z:
        with z.open('alternateNamesV2.txt') as f:
            for line in io.TextIOWrapper(f, encoding='utf-8'):
                c = line.rstrip('\n').split('\t')
                if len(c) < 8:
                    continue
                lang = UI_LANG_TAGS.get(c[2])
                if lang is None or c[6] == '1' or c[7] == '1':
                    continue
                gid = int(c[1])
                name = c[3].strip()
                if gid not in wanted or not name:
                    continue
                key = (0 if c[4] == '1' else 1, 1 if c[5] == '1' else 0, 0 if c[2] == 'zh-TW' else 1)
                d = best.setdefault(gid, {})
                if lang not in d or key < d[lang][0]:
                    d[lang] = (key, name)
    return {gid: {lang: v[1] for lang, v in d.items()} for gid, d in best.items()}


def ui_names(display, romanized, own):
    """一个地点在各界面语言里的名字（模块说明里的顺序）。own：GeoNames 里这个地点的各语言名字。"""
    result = {'zh-Hant': own.get('zh-Hant') or to_traditional(display), 'ja': own.get('ja') or display}
    latin = own.get('en') or romanized or display
    result['en'] = latin
    for lang in ('ko', 'fr', 'es', 'it', 'de', 'ru', 'vi'):
        result[lang] = own.get(lang) or latin
    return result


def write_string(out, s):
    data = s.encode('utf-8')
    n = len(data)
    while n >= 0x80:
        out.write(bytes([(n & 0x7F) | 0x80]))
        n >>= 7
    out.write(bytes([n]))
    out.write(data)


def main(cities_zip, alt_zip, admin1_path, admin2_path, country_path, out_path,
         n03_zip=None, chn_geojson=None, boundaries_out=None):
    codes = {}
    places = read_cities(cities_zip, codes)
    admin = read_admin(admin1_path, admin2_path, country_path)
    admin_gids = {v[0] for v in admin.values()}
    japan = {gid for gid, c in codes.items() if c[1] == 'JP'} | {v[0] for k, v in admin.items() if k.split('.')[0] == 'JP'}
    names = read_names(alt_zip, set(places) | admin_gids, japan)
    aliases = read_aliases(alt_zip, set(places) | admin_gids)

    strings, string_index = [], {}
    def sid(s):
        if s not in string_index:
            string_index[s] = len(strings)
            strings.append(s)
        return string_index[s]

    groups, group_index = [], {}
    def group(gid, *extra):
        key = tuple(sorted(aliases.get(gid, set()) | {e for e in extra if e}))
        if not key:
            return -1
        if key not in group_index:
            group_index[key] = len(groups)
            groups.append(key)
        return group_index[key]

    def admin_group(code):
        a = admin.get(code)
        return group(a[0], a[1], a[2]) if a else -1

    # 每行：(纬度, 经度, 显示名, 标记, 4 个写法组, 行政区, 代表哪个行政区 / None)
    rows = []
    feature = {}
    for gid, (lat, lon, local, seat) in places.items():
        ascii_name, cc, a1, a2, fcode = codes[gid]
        name = names.get(gid, local)
        romanized = local if is_latin(local) else ascii_name
        rows.append([lat, lon, sid(name), 1 if seat else 0, group(gid, name, local, ascii_name),
                     admin_group(f'{cc}.{a1}.{a2}') if a2 else -1, admin_group(f'{cc}.{a1}') if a1 else -1, admin_group(cc),
                     -1, None, fcode, gid, gid, romanized])
    # 每行：…, [12] 各语言名字从哪个 geonameid 取（None 不取）, [13] 罗马字名

    regions = []
    if n03_zip:
        import os
        sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))   # python -I 时脚本所在的文件夹不在 sys.path 里
        import boundaries
        import romaji
        regions = boundaries.read_n03(n03_zip) + boundaries.read_geoboundaries(chn_geojson, 'CN')
        points = boundaries.write(regions, boundaries_out)
        loc = boundaries.Locator(regions)
        for row in rows:
            row[8] = loc.region_of(row[1], row[0])

        # 日本的行政中心放在了以市町村名开头的街区上（市川南、調布ヶ丘），又没有市町村本身的名字：显示市町村名
        renamed = []
        for row in rows:
            if not (row[3] & 1) or row[8] < 0 or regions[row[8]].country != 'JP':
                continue
            reg = regions[row[8]].name
            stem = reg[:-1] if reg[-1] in '市町村区' else reg
            own = aliases.get(row[11], set()) | {strings[row[2]], places[row[11]][2]}
            if reg not in own and stem not in own and any(n.startswith(stem) for n in own):
                renamed.append(f'{strings[row[2]]} -> {reg}')
                row[2] = sid(reg)
                row[12] = None   # 街区（市川南）的外文名不是这个市町村的；罗马字名照用 ASCII 名
        print(f'{len(renamed)} seats renamed to their municipality: {", ".join(renamed)}')

        # 日本：都道府县名 → 一级编号；(一级编号, 日文名) → 二级行政区（GeoNames）
        pref_code, adm2_by_name = {}, {}
        for code, (gid, nm, _) in admin.items():
            parts = code.split('.')
            if parts[0] != 'JP':
                continue
            for alias in aliases.get(gid, ()):
                if len(parts) == 2:
                    pref_code.setdefault(alias, code)
                elif len(parts) == 3:
                    adm2_by_name.setdefault(('.'.join(parts[:2]), alias), code)

        unmatched = [reg.name for ri, reg in enumerate(regions) if reg.country == 'JP']
        romaji_of = romaji.romanize(unmatched)
        print(f'{len(romaji_of)} of {len(set(unmatched))} Japanese municipality names romanized')

        seats_in = {}
        for i, row in enumerate(rows):
            if row[8] >= 0 and row[3] & 1:
                seats_in.setdefault(row[8], []).append(i)
        representative = {}   # 行政区 → rows 里的下标
        synthetic = matched = 0
        for ri, reg in enumerate(regions):
            if reg.country != 'JP':
                continue
            seats = seats_in.get(ri, [])
            if reg.is_tokyo_ward:
                ward = [i for i in seats if rows[i][10] == 'PPLA2']
                if ward:
                    representative[ri] = ward[0]
                    continue
            elif seats:
                continue
            pcode = pref_code.get(reg.prefecture)
            acode = adm2_by_name.get((pcode, reg.name)) if pcode else None
            a = admin.get(acode) if acode else None
            matched += a is not None
            display = (names.get(a[0]) if a else None) or reg.name
            romanized = a[2] if a else romaji_of.get(reg.name)
            self_group = group(a[0], reg.name, a[1], a[2]) if a else group(-1, reg.name, romanized)
            x0, y0, x1, y1 = reg.bbox
            representative[ri] = len(rows)
            rows.append([(y0 + y1) / 2, (x0 + x1) / 2, sid(display), 2, self_group, -1,
                         admin_group(pcode) if pcode else -1, admin_group('JP'), ri, None, 'REGION', None,
                         a[0] if a else None, romanized])
            synthetic += 1
        for ri, i in representative.items():
            rows[i][9] = ri
        print(f'{len(regions)} regions, {points} boundary points -> {boundaries_out}; '
              f'{synthetic} region places ({matched} matched to GeoNames admin2), {len(representative)} representatives')

    rows.sort(key=lambda r: (r[0], r[1], r[2]))   # 按纬度排，压缩率好一点；加载时会重新分格子
    rep = [-1] * len(regions)
    for i, row in enumerate(rows):
        if row[9] is not None:
            rep[row[9]] = i
    for g in groups:
        for s in g:
            sid(s)

    version = 5 if regions else 3
    rom_ids, tables = [], {}
    if version >= 5:
        own_names = read_ui_names(alt_zip, {r[12] for r in rows if r[12] is not None})
        for row in rows:
            display = strings[row[2]]
            rom = row[13] if row[13] and row[13] != display else None
            rom_ids.append(sid(rom) if rom else -1)
            row.append(ui_names(display, rom, own_names.get(row[12], {}) if row[12] is not None else {}))
        for lang in UI_LANGS:
            pairs = []
            for i, row in enumerate(rows):
                base = strings[row[2]] if lang in ('zh-Hant', 'ja') or rom_ids[i] < 0 else strings[rom_ids[i]]
                if row[-1][lang] != base:
                    pairs.append((i, sid(row[-1][lang])))
            tables[lang] = pairs
        print('names per language (differing from the base):', {k: len(v) for k, v in tables.items()})
        cjk = sum(1 for row in rows if has_cjk(row[-1]['en']))
        print(f'{cjk} places still shown in CJK in the English UI')
    buf = io.BytesIO()
    buf.write(struct.pack('<ii', version, len(rows)))
    for row in rows:
        buf.write(struct.pack('<ffiBiiii', *row[:8]))
        if version >= 4:
            buf.write(struct.pack('<i', row[8]))
    buf.write(struct.pack('<i', len(strings)))
    for s in strings:
        write_string(buf, s)
    buf.write(struct.pack('<i', len(groups)))
    for g in groups:
        buf.write(struct.pack('<H', len(g)))
        for s in g:
            buf.write(struct.pack('<i', string_index[s]))
    if version >= 4:
        buf.write(struct.pack('<i', len(regions)))
        for r in rep:
            buf.write(struct.pack('<i', r))
    if version >= 5:
        for r in rom_ids:
            buf.write(struct.pack('<i', r))
        buf.write(struct.pack('<i', len(UI_LANGS)))
        for lang in UI_LANGS:
            write_string(buf, lang)
            buf.write(struct.pack('<i', len(tables[lang])))
            prev = 0
            for i, v in tables[lang]:
                buf.write(struct.pack('<ii', i - prev, v))
                prev = i
    with gzip.open(out_path, 'wb', compresslevel=9) as f:
        f.write(buf.getvalue())

    localized = sum(1 for gid in places if gid in names)
    with_admin1 = sum(1 for r in rows if r[6] >= 0)
    in_region = sum(1 for r in rows if r[8] >= 0)
    print(f'version {version}: {len(rows)} places ({localized} with zh/ja names, {with_admin1} with admin1, {in_region} in a region), '
          f'{len(strings)} strings, {len(groups)} alias groups -> {out_path}')


if __name__ == '__main__':
    if len(sys.argv) not in (7, 10):
        sys.exit(__doc__)
    main(*sys.argv[1:])
