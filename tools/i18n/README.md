# 界面文字的翻译（docs/design/i18n-setup-wizard.md）

- `wrap.py`：把源代码里的中文界面文字包装成 `L("…")` / `{l:T Text='…'}`（第 2 步用过；新写的文字直接手写包装）。
- `allow.txt`：不用翻译的（日志、搜索词、贺卡内容…）。
- `TRANSLATING.md`：翻译规则和词表。
- `check_table.py`：检查一份译文（缺的、多余的、变量、简体字、英文里剩的中文）。
- `merge_table.py`：把翻好的几段合进 `Assets/i18n/{语言}.json`。

## 加了新的界面文字以后

1. 导出全部句子：
   ```
   $env:SMARTPHOTO_I18N_EXPORT = "…\keys.json"; dotnet test SmartPhoto.Tests --filter Source_KeysAreReadable
   ```
2. 测试 `Tables_MatchSourceKeys` 会列出每种翻完的语言缺哪几句。按 `TRANSLATING.md` 翻好，存成 `{"中文": "译文"}`。
3. `python check_table.py keys.json 译文.json 语言`（缺的会报出来，只翻新句子时忽略「缺」那几行）。
4. `python merge_table.py keys.json ../../Assets/i18n/语言.json 译文.json`。
