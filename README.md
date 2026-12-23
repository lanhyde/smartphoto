# SmartPhoto

A photo app for Windows 11. Organize, view and edit your photos; face grouping, search by content, memories, maps and more all run on your PC. Your photos are never uploaded.

- Download, privacy policy and support: <https://lanhyde.github.io/smartphoto-site/>
- Interface in 11 languages (source language: Simplified Chinese). Code comments are in Chinese.
- If SmartPhoto is useful to you, you can [buy me a coffee on GitHub Sponsors](https://github.com/sponsors/lanhyde).
- [Code signing policy](https://lanhyde.github.io/smartphoto-site/code-signing.html)

[中文说明](#中文)

## Building

Requirements: Windows 11 x64, .NET 10 SDK, and either Visual Studio 2026 with the "WinUI application development" workload or just the command line. Windows App SDK 2.7 is restored from NuGet. AI models and music are stored with [Git LFS](https://git-lfs.com/), so install it before cloning.

```powershell
dotnet build SmartPhoto.csproj -c Debug -p:Platform=x64
dotnet test SmartPhoto.Tests -p:Platform=x64
```

To debug, run the "SmartPhoto (Package)" profile in Visual Studio. When building from the command line only, the package layout (`bin\x64\Debug\…\win-x64\AppX`) may not be refreshed; copy the new build output into it before launching.

Installer (unpackaged, self-contained MSI, built with WiX 5):

```powershell
powershell -ExecutionPolicy Bypass -File tools\installer\build-msi.ps1
```

## Layout

| Folder | Contents |
| --- | --- |
| `SmartPhoto.Core/` | Everything that does not depend on the UI: scanning, metadata, database, thumbnails, people, scene search, editing, memories, backup, private album, LocalSend |
| `Views/`, `Controls/`, `MainWindow.*.cs`, `ViewModels/` | WinUI 3 interface |
| `Imaging/`, `Platform/`, `Import/` | Windows-specific parts: decoding, Win2D, notifications, phone import, Spotify |
| `Localization/`, `Assets/i18n/` | Interface text; translations for 10 languages in `Assets/i18n/*.json` (`tools/i18n/` has the notes and checker) |
| `Assets/` | Bundled models, place and boundary data, music, map, card artwork |
| `SmartPhoto.Tests/` | xUnit tests |
| `tools/` | Scripts that produce the data in `Assets/` (places, boundaries, music, model conversion, license list, installer) |

Comments in the code often refer to `docs/design/*.md`. Those are the author's design notes and are not part of this repository.

After adding a NuGet package or changing a model, regenerate the third-party notices:

```powershell
python tools/licenses/build_notices.py
```

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

Copyright (C) 2026 lan hyde

SmartPhoto is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version. It is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See [LICENSE](LICENSE) for details.

The app icon is not covered by this license; see [ASSETS.md](ASSETS.md). Third-party libraries, models, data, music and fonts keep their own licenses; see [Assets/THIRD-PARTY-NOTICES.txt](Assets/THIRD-PARTY-NOTICES.txt).

---

## 中文

Windows 11 上的照片应用：整理、查看、编辑照片，人物识别、按内容搜索、回忆、地图等都在本机完成，照片不上传。

- 下载、隐私政策、支持：<https://lanhyde.github.io/smartphoto-site/>
- 界面有 11 种语言（源语言是简体中文），代码注释是中文。
- 觉得好用的话，欢迎在 [GitHub Sponsors](https://github.com/sponsors/lanhyde) 请我喝杯咖啡。

编译要 Windows 11 x64、.NET 10 SDK，以及 Visual Studio 2026（「WinUI 应用程序开发」工作负载）或命令行；模型和配乐用 Git LFS 存放，克隆前先装好。命令见上面的 Building 一节。

代码注释里提到的 `docs/design/*.md` 是作者的设计笔记，不在这个仓库里。

许可证：GPL-3.0（见 `LICENSE`）。应用图标不在这个许可证范围内（见 `ASSETS.md`）；第三方组件各自的许可证见 `Assets/THIRD-PARTY-NOTICES.txt`。
