"""检查翻译（docs/design/i18n-setup-wizard.md 第 4 节、tools/i18n/TRANSLATING.md）。

用法：python check_table.py 句子.json 译文.json 语言
  句子.json：导出的句子（LocalizationKeysTests.Source_KeysAreReadable，设 SMARTPHOTO_I18N_EXPORT）或其中一段
  译文.json：{"中文": "译文" 或 {"one": …, "other": …}}
没有问题时什么都不打印，退出码 0。
"""
import json, re, sys

PLURAL = {"en": {"one", "other"}, "de": {"one", "other"}, "it": {"one", "other"}, "es": {"one", "other"},
          "fr": {"one", "other"}, "ru": {"one", "few", "many", "other"}}
# 只在简体里用的常见字（繁中里出现就是漏改了）
SIMPLIFIED = set("这们个说时图设删录视频选择网络连发现务门见长电开关为与从对过还进机让应问题样书轻钟库览储载变动传图标页处击边数码态显认识别该类脑单复杂简缩扫码适贺宠证档译语读写错误")
HOLE = re.compile(r"\{\{|\}\}|\{(\d+)(,[^:}]*)?(:[^}]*)?\}|[{}]")
CJK = re.compile("[" + "".join(chr(a) + "-" + chr(b) for a, b in [(0x3040, 0x30FF), (0x4E00, 0x9FFF), (0x3000, 0x303F), (0xFF00, 0xFFEF)]) + "]+")


def holes(s, fmt):
    if not fmt:
        return set(), []
    found, bad = set(), []
    for m in HOLE.finditer(s):
        t = m.group(0)
        if t in ("{{", "}}"):
            continue
        if m.group(1) is None:
            bad.append(f"单独的大括号 {t!r}（字面的要写成 {{{{ }}}}）")
        else:
            found.add(int(m.group(1)))
    return found, bad


def main(keys_path, table_path, lang):
    keys = {k["key"]: k for k in json.load(open(keys_path, encoding="utf-8"))}
    table = json.load(open(table_path, encoding="utf-8"))
    problems = []
    for k in keys:
        if k not in table:
            problems.append(f"缺：{k!r}")
    for k, v in table.items():
        if k not in keys:
            problems.append(f"多余（原文里没有）：{k!r}")
            continue
        fmt = keys[k]["format"]
        src = k.split("|", 1)[1] if "|" in k else k
        want, _ = holes(src, fmt)
        forms = [v] if isinstance(v, str) else list(v.values()) if isinstance(v, dict) else None
        if forms is None:
            problems.append(f"格式不对：{k!r}")
            continue
        if isinstance(v, dict):
            allowed = PLURAL.get(lang)
            if allowed is None:
                problems.append(f"{lang} 不分单复数：{k!r}")
            elif "other" not in v or not set(v) <= allowed:
                problems.append(f"单复数只能用 {sorted(allowed)}，而且要有 other：{k!r}")
            elif set(v) != allowed:
                problems.append(f"单复数要写全 {sorted(allowed)}：{k!r}")
            if not fmt:
                problems.append(f"没有变量的句子不能分单复数：{k!r}")
        for f in forms:
            if not isinstance(f, str) or not f.strip():
                problems.append(f"空的：{k!r}")
                continue
            got, bad = holes(f, fmt)
            for b in bad:
                problems.append(f"{b}：{k!r} → {f!r}")
            if got != want:
                problems.append(f"变量不一致 {sorted(want)} → {sorted(got)}：{k!r} → {f!r}")
            if "|" in k and k.split("|", 1)[0] + "|" in f:
                problems.append(f"译文里带了提示：{k!r} → {f!r}")
            if lang == "zh-Hant":
                s = sorted(set(c for c in f if c in SIMPLIFIED))
                if s:
                    problems.append(f"简体字 {''.join(s)}：{k!r} → {f!r}")
            if lang in ("en", "fr", "de", "es", "it", "ru", "vi", "ko"):
                left = re.findall(CJK, f.replace("年賀状", ""))
                if left:
                    problems.append(f"还有中文 / 日文 {left}：{k!r} → {f!r}")
    for p in problems:
        print(p)
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main(*sys.argv[1:4]))
