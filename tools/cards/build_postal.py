"""邮编 → 住所的数据（docs/design/card-address.md 第 4 节）。

把日本郵便的「住所の郵便番号（UTF-8 形式）」utf_ken_all.zip 转成应用用的 Assets/cards/postal.bin.gz。
邮编数据日本郵便不主张著作权、可以自由分发（https://www.post.japanpost.jp/service/search/zipcode/download/readme.html）。

    python -I build_postal.py <utf_ken_all.zip> <输出 postal.bin.gz>

格式（小端，整体 gzip）：
    "SPZ1"
    uint32 字符串个数，每个：uint16 字节数 + UTF-8
    uint32 记录个数，每条：uint32 邮编（7 位数字当整数）、uint32 都道府県、uint32 市区町村、uint32 町域（都是字符串下标）
记录按邮编排序，同一个邮编的几条按原文件的顺序（第一条是最常用的）。

町域的整理：
    「以下に掲載がない場合」「○○の次に番地がくる場合」→ 空（只填到市区町村）
    「○○村一円」（整个村一个邮编）→ 空
    括号里的说明「（１〜１９丁目）」「（次のビルを除く）」「（地階・階層不明）」→ 去掉
    整理以后同一个邮编里重复的町域只留一条
"""
import csv
import gzip
import io
import re
import struct
import sys
import zipfile

PAREN = re.compile(r"（[^）]*）")


def clean_town(city: str, town: str) -> str:
    if town == "以下に掲載がない場合" or "の次に番地がくる場合" in town:
        return ""
    if town.endswith("一円") and len(town) > 2 and city.endswith(town[:-2]):
        return ""
    town = PAREN.sub("", town)
    # 括号没关上的（旧格式会分成几行；UTF-8 格式里没有，保险起见）
    if "（" in town:
        town = town[: town.index("（")]
    return town.strip()


def main(src: str, dst: str) -> None:
    with zipfile.ZipFile(src) as z:
        name = next(n for n in z.namelist() if n.lower().endswith(".csv"))
        rows = list(csv.reader(io.TextIOWrapper(z.open(name), encoding="utf-8")))

    strings: list[str] = []
    index: dict[str, int] = {}

    def sid(s: str) -> int:
        if s not in index:
            index[s] = len(strings)
            strings.append(s)
        return index[s]

    sid("")
    records: list[tuple[int, int, int, int, int]] = []
    seen: set[tuple[int, int, int, int]] = set()
    for order, r in enumerate(rows):
        code = r[2].strip()
        if len(code) != 7 or not code.isdigit():
            raise ValueError(f"邮编格式不对：{r}")
        pref, city, town = r[6], r[7], clean_town(r[7], r[8])
        key = (int(code), sid(pref), sid(city), sid(town))
        if key in seen:
            continue
        seen.add(key)
        records.append((*key, order))
    records.sort(key=lambda x: (x[0], x[4]))

    out = io.BytesIO()
    out.write(b"SPZ1")
    out.write(struct.pack("<I", len(strings)))
    for s in strings:
        b = s.encode("utf-8")
        out.write(struct.pack("<H", len(b)))
        out.write(b)
    out.write(struct.pack("<I", len(records)))
    for code, p, c, t, _ in records:
        out.write(struct.pack("<IIII", code, p, c, t))
    raw = out.getvalue()
    with gzip.open(dst, "wb", compresslevel=9) as f:
        f.write(raw)
    zips = len({r[0] for r in records})
    print(f"行 {len(rows)} → 记录 {len(records)}（邮编 {zips} 个），字符串 {len(strings)}，"
          f"未压缩 {len(raw) / 1e6:.2f} MB")


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
