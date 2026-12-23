# Contributing

Thanks for your interest in SmartPhoto. This is a small project maintained by one person in their spare time, so replies may take a while.

## Reporting problems

Open an issue with:

- what you did, what you expected and what happened;
- your Windows version and the SmartPhoto version (Settings › About);
- if the app crashed, the `crash.log` from the data folder (Settings › Diagnostics). Check it first: it contains file paths from your PC.

Please do not attach personal photos. If a problem only happens with a particular file, describe it (camera, format, size) or share a file you are happy to make public.

## Pull requests

- For anything larger than a small fix, open an issue first so we can agree on the approach.
- Build and run the tests before sending (see the README):
  `dotnet build SmartPhoto.csproj -c Debug -p:Platform=x64` and `dotnet test SmartPhoto.Tests -p:Platform=x64`.
- New interface text is written in Simplified Chinese in the code and needs entries in all 10 translation files in `Assets/i18n/`; `tools/i18n/` has a checker. If you cannot translate, leave a note in the pull request.
- If you add a library, model, font, data set or music, it must allow redistribution under terms compatible with GPL-3.0. Add it to `tools/licenses/build_notices.py` and regenerate `Assets/THIRD-PARTY-NOTICES.txt`.
- By sending a pull request you agree that your contribution is licensed under GPL-3.0, the license of this repository.

---

# 参与（中文）

- **报告问题**：写清楚做了什么、预期和实际结果、Windows 和 SmartPhoto 的版本；崩溃时附上数据文件夹里的 `crash.log`（设置 › 诊断，里面有你电脑上的文件路径，先看一下）。请不要附个人照片。
- **提交 PR**：大的改动先开 issue 商量；提交前编译并跑测试；新的界面文字用简体中文写在代码里，并在 `Assets/i18n/` 的 10 个翻译文件里加上对应条目；加库、模型、字体、数据、音乐时，许可证要允许以兼容 GPL-3.0 的方式再分发，并更新第三方许可证清单。
- 提交 PR 即表示你同意你的贡献按本仓库的许可证 GPL-3.0 授权。
