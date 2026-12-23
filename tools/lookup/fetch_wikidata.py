# 视觉查询的名字表：从 Wikidata 取（docs/design/visual-lookup.md 第 4 节）。
#
# 只发通用的查询（品种、物种、按国家的地标），不带任何照片、位置或用户信息。
# Wikidata 官方查询服务（query.wikidata.org）常常限流，默认用 QLever 的 Wikidata 镜像（同一份数据，CC0）。
#
#   python fetch_wikidata.py            → cache/*.json（每个查询一份，已有的不重下）→ items.json
#   python fetch_wikidata.py --refresh  → 全部重下
#
# items.json 提交进仓库：之后算特征、打包（encode 工具）不用联网。
import json, os, re, sys, time, urllib.parse, urllib.request

UA = 'SmartPhotoLabelTable/1.0 (offline label table builder)'
EP = 'https://qlever.dev/api/wikidata'
HERE = os.path.dirname(os.path.abspath(__file__))
CACHE = os.path.join(HERE, 'cache')
PFX = '''PREFIX wd: <http://www.wikidata.org/entity/>
PREFIX wdt: <http://www.wikidata.org/prop/direct/>
PREFIX wikibase: <http://wikiba.se/ontology#>
PREFIX rdfs: <http://www.w3.org/2000/01/rdf-schema#>
PREFIX skos: <http://www.w3.org/2004/02/skos/core#>
PREFIX schema: <http://schema.org/>
'''


def query(sparql):
    data = urllib.parse.urlencode({'query': PFX + sparql}).encode()
    req = urllib.request.Request(EP, data=data, headers={
        'User-Agent': UA, 'Accept': 'application/sparql-results+json',
        'Content-Type': 'application/x-www-form-urlencoded'})
    for attempt in range(4):
        try:
            with urllib.request.urlopen(req, timeout=600) as r:
                return json.load(r)['results']['bindings']
        except Exception as e:
            print('  retry', attempt, e, file=sys.stderr)
            time.sleep(15)
    raise RuntimeError('query failed')


NAMES = '''
  OPTIONAL { ?item rdfs:label ?zhs FILTER(LANG(?zhs) = "zh-hans") }
  OPTIONAL { ?item rdfs:label ?zhc FILTER(LANG(?zhc) = "zh-cn") }
  OPTIONAL { ?item rdfs:label ?zh FILTER(LANG(?zh) = "zh") }
  OPTIONAL { ?item rdfs:label ?ja FILTER(LANG(?ja) = "ja") }
  OPTIONAL { ?item rdfs:label ?en FILTER(LANG(?en) = "en") }
'''


def main_query(where, min_links, limit):
    return f'''SELECT DISTINCT ?item ?links ?zhs ?zhc ?zh ?ja ?en ?taxon ?coord WHERE {{
  {where}
  ?item wikibase:sitelinks ?links . FILTER(?links >= {min_links})
  OPTIONAL {{ ?item wdt:P225 ?taxon }}
  OPTIONAL {{ ?item wdt:P625 ?coord }}
  {NAMES}
}} ORDER BY DESC(?links) LIMIT {limit}'''


# 地标：只要这些类型（含子类）；城市、行政区之类不要（第 0 步出现过「熊本市」「秦城监狱」）
LANDMARK_TYPES = ' '.join('wd:' + q for q in [
    'Q44539',    # temple
    'Q845945',   # Shinto shrine
    'Q16970',    # church building
    'Q2977',     # cathedral
    'Q32815',    # mosque
    'Q23413',    # castle
    'Q16560',    # palace
    'Q12518',    # tower
    'Q11303',    # skyscraper
    'Q12280',    # bridge
    'Q199451',   # pagoda
    'Q33506',    # museum
    'Q4989906',  # monument
    'Q179700',   # statue
    'Q22698',    # park
    'Q1107656',  # garden
    'Q53060',    # gate
    'Q16748868', # city walls
    'Q483110',   # stadium
    'Q194195',   # amusement park
    'Q43501',    # zoo
    'Q2281788',  # public aquarium
    'Q202570',   # Ferris wheel
    'Q1248784',  # airport
    'Q55488',    # railway station（只留有名的：链接数门槛高）
    'Q174782',   # square
    'Q2232001',  # cave temple / grottoes
    'Q570116',   # tourist attraction
    'Q811979',   # architectural structure（有名的建筑大多在这下面；按链接数取前面的）
    'Q42948',    # wall（长城）
    'Q57821',    # fortification
    'Q8502',     # mountain
    'Q23397',    # lake
    'Q34038',    # waterfall
])
LANDMARK_EXCLUDE = ' '.join('wd:' + q for q in [
    'Q515', 'Q1549591', 'Q494721', 'Q748149', 'Q1637706', 'Q5327704', 'Q3957', 'Q532', 'Q1059478', 'Q13218391',
    'Q200250', 'Q174844', 'Q6256', 'Q40357', 'Q1093829', 'Q15284', 'Q486972',
])  # 城市、町、村、行政区、监狱、国家……只看 P31 本身（顺着子类往上找会误伤：Wikidata 的类别链常常绕到「居民点」）


def landmark(where_country, min_links, limit):
    return main_query(f'''{where_country}
  ?item wdt:P625 ?coord .
  ?item wdt:P31/wdt:P279* ?t . VALUES ?t {{ {LANDMARK_TYPES} }}
  FILTER NOT EXISTS {{ ?item wdt:P31 ?bad . VALUES ?bad {{ {LANDMARK_EXCLUDE} }} }}''', min_links, limit)


# （类别, 查询）
QUERIES = {
    'dog': ('dog', main_query('?item wdt:P31 wd:Q39367 .', 5, 170)),
    'cat': ('cat', main_query('?item wdt:P31 wd:Q43577 .', 5, 60)),
    'bird': ('bird', main_query('?item wdt:P105 wd:Q7432 ; wdt:P171+ wd:Q5113 .', 40, 320)),
    'animal': ('animal', main_query('''?item wdt:P105 wd:Q7432 ; wdt:P171+ wd:Q729 .
  FILTER NOT EXISTS { ?item wdt:P171+ wd:Q5113 }
  FILTER(?item NOT IN (wd:Q15978631, wd:Q144, wd:Q146, wd:Q26972265))''', 80, 220)),
    'plant_species': ('plant', main_query('?item wdt:P105 wd:Q7432 ; wdt:P171+ wd:Q756 .', 45, 450)),
    'plant_genus': ('plant', main_query('?item wdt:P105 wd:Q34740 ; wdt:P171+ wd:Q756 .', 40, 300)),
    'food_dish': ('food', main_query('?item wdt:P31/wdt:P279* wd:Q746549 .', 15, 600)),
    'food_food': ('food', main_query('?item wdt:P31 wd:Q2095 .', 25, 200)),
    'landmark_jp': ('landmark', landmark('?item wdt:P17 wd:Q17 .', 12, 1400)),
    'landmark_cn': ('landmark', landmark('?item wdt:P17 wd:Q148 .', 12, 1400)),
    'landmark_tw_kr': ('landmark', landmark('?item wdt:P17 ?c . VALUES ?c { wd:Q865 wd:Q884 }', 25, 300)),
    'landmark_world': ('landmark', landmark('', 50, 900)),
}


def fetch(name, sparql, refresh):
    path = os.path.join(CACHE, f'{name}.json')
    if os.path.exists(path) and not refresh:
        return json.load(open(path, encoding='utf8'))
    t = time.time()
    rows = query(sparql)
    json.dump(rows, open(path, 'w', encoding='utf8'), ensure_ascii=False)
    print(f'{name}: {len(rows)} rows, {time.time() - t:.1f}s')
    time.sleep(1)
    return rows


def val(r, k):
    return r[k]['value'] if k in r else None


def qid(uri):
    return uri.rsplit('/', 1)[1]


def good(s):
    return bool(s) and not re.fullmatch(r'Q\d+', s)


def chunks(xs, n):
    for i in range(0, len(xs), n):
        yield xs[i:i + n]


def aux(name, ids, body, refresh):
    """按编号补别名、维基百科条目名、所在城市（分开查，避免一行一行乘起来）。"""
    rows = []
    for k, part in enumerate(chunks(ids, 400)):
        values = ' '.join('wd:' + q for q in part)
        rows += fetch(f'{name}_{k}', f'SELECT * WHERE {{ VALUES ?item {{ {values} }} {body} }}', refresh)
    return rows


def main():
    refresh = '--refresh' in sys.argv
    os.makedirs(CACHE, exist_ok=True)
    items = {}
    for name, (cat, sparql) in QUERIES.items():
        for r in fetch(name, sparql, refresh):
            q = qid(val(r, 'item'))
            if q in items:
                continue   # 先来的类别优先（狗的品种不会再进「别的动物」）
            zh = next((v for v in (val(r, 'zhs'), val(r, 'zhc'), val(r, 'zh')) if good(v)), None)
            ja, en = val(r, 'ja'), val(r, 'en')
            if not good(en) or not (zh or good(ja)):
                continue
            it = {'id': q, 'cat': cat, 'links': int(val(r, 'links')), 'zh': zh, 'ja': ja if good(ja) else None, 'en': en}
            if val(r, 'taxon'):
                it['sci'] = val(r, 'taxon')
            m = re.match(r'Point\(([-\d.]+) ([-\d.]+)\)', val(r, 'coord') or '', re.I)
            if m and cat == 'landmark':
                it['lon'], it['lat'] = round(float(m.group(1)), 5), round(float(m.group(2)), 5)
            items[q] = it
    for line in open(os.path.join(HERE, 'extras.tsv'), encoding='utf8'):
        # 补充：Wikidata 里有、但上面的查询漏掉的（按英文名找，取链接最多的那个）
        line = line.strip()
        if not line or line.startswith('#'):
            continue
        cat, en = line.split('\t')[:2]
        rows = fetch('extra_' + re.sub(r'\W+', '_', en.lower()), f'''SELECT ?item ?links ?zhs ?zhc ?zh ?ja ?en ?taxon WHERE {{
  ?item rdfs:label "{en}"@en ; wikibase:sitelinks ?links . OPTIONAL {{ ?item wdt:P225 ?taxon }} {NAMES}
}} ORDER BY DESC(?links) LIMIT 1''', refresh)
        if not rows:
            print('extra not found:', en, file=sys.stderr)
            continue
        r = rows[0]
        q = qid(val(r, 'item'))
        zh = next((v for v in (val(r, 'zhs'), val(r, 'zhc'), val(r, 'zh')) if good(v)), None)
        it = {'id': q, 'cat': cat, 'links': int(val(r, 'links')), 'zh': zh, 'ja': val(r, 'ja'), 'en': en}
        if val(r, 'taxon'):
            it['sci'] = val(r, 'taxon')
        items[q] = it

    ids = sorted(items, key=lambda q: int(q[1:]))   # 补别名、条目名只查 Wikidata 里的
    for line in open(os.path.join(HERE, 'manual.tsv'), encoding='utf8'):
        if not line.strip() or line.startswith('#'):
            continue
        f = line.rstrip('\n').split('\t')
        cat, q, zh, ja, en = f[:5]
        it = {'id': q, 'cat': cat, 'links': 0, 'zh': zh, 'ja': ja, 'en': en}
        if len(f) > 5 and f[5]:
            it['alias'] = {'any': f[5].split('|')}
        items[q] = it
    for r in aux('alias', ids, '''?item skos:altLabel ?alias .
  FILTER(LANG(?alias) IN ("zh-hans", "zh-cn", "zh", "ja", "en"))''', refresh):
        it = items[qid(val(r, 'item'))]
        lang = r['alias'].get('xml:lang', 'en')
        lang = 'zh' if lang.startswith('zh') else lang
        it.setdefault('alias', {}).setdefault(lang, [])
        a = val(r, 'alias')
        if a not in it['alias'][lang] and len(it['alias'][lang]) < 6 and len(a) <= 40:
            it['alias'][lang].append(a)
    for r in aux('wiki', ids, '''?w schema:about ?item ; schema:isPartOf ?site ; schema:name ?title .
  VALUES ?site { <https://zh.wikipedia.org/> <https://ja.wikipedia.org/> <https://en.wikipedia.org/> }''', refresh):
        it = items[qid(val(r, 'item'))]
        it.setdefault('wiki', {})[val(r, 'site').split('//')[1].split('.')[0]] = val(r, 'title')
    lm = [q for q in ids if items[q]['cat'] == 'landmark']
    for r in aux('city', lm, '''?item wdt:P131+ ?city . ?city wdt:P31/wdt:P279* wd:Q515 .
  OPTIONAL { ?city rdfs:label ?czh FILTER(LANG(?czh) IN ("zh-hans", "zh-cn", "zh")) }
  OPTIONAL { ?city rdfs:label ?cja FILTER(LANG(?cja) = "ja") }
  OPTIONAL { ?city rdfs:label ?cen FILTER(LANG(?cen) = "en") }''', refresh):
        it = items[qid(val(r, 'item'))]
        if 'city' not in it and val(r, 'cen'):
            it['city'] = {'zh': val(r, 'czh'), 'ja': val(r, 'cja'), 'en': val(r, 'cen')}

    out = [items[q] for q in ids] + [it for q, it in items.items() if q.startswith('x-')]
    json.dump(out, open(os.path.join(HERE, 'items.json'), 'w', encoding='utf8'), ensure_ascii=False, indent=0)
    from collections import Counter
    print('items', len(out), dict(Counter(it['cat'] for it in out)))


main()
