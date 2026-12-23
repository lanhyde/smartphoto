"""把翻好的几段合进一种语言的表（tools/i18n/README.md）。

用法：python merge_table.py 句子.json 表.json 段1.json [段2.json …]
  句子.json：导出的全部句子（SMARTPHOTO_I18N_EXPORT）
  表.json：Assets/i18n/{语言}.json，没有就新建；已有的译文保留，段里的覆盖
按句子在源代码里出现的顺序写（改动好对比）；源代码里已经没有的句子去掉。
"""
import json, os, sys


def main(keys_path, table_path, *parts):
    order = [k["key"] for k in json.load(open(keys_path, encoding="utf-8"))]
    table = json.load(open(table_path, encoding="utf-8")) if os.path.exists(table_path) else {}
    for p in parts:
        table.update(json.load(open(p, encoding="utf-8")))
    known = set(order)
    dropped = [k for k in table if k not in known]
    out = {k: table[k] for k in order if k in table}
    with open(table_path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(out, f, ensure_ascii=False, indent=1)
        f.write("\n")
    print(f"{table_path}: {len(out)} / {len(order)} 句" + (f"，去掉 {len(dropped)} 句原文里已经没有的" if dropped else ""))


if __name__ == "__main__":
    main(*sys.argv[1:])
