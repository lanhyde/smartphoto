# SmartPhoto

A photo app for Windows 11. Organize, view and edit your photos; face grouping, search by content, memories, maps and more all run on your PC. Your photos are never uploaded.

**[Download for Windows 11](https://lanhyde.github.io/smartphoto-site/download/en.html)** (free, no ads, 11 interface languages), or install it with winget:

```powershell
winget install lanhyde.SmartPhoto -s winget
```

![The library in SmartPhoto: photos grouped by day](.github/images/library.jpg)

| Search by what is in the photo | Memories from trips and events |
| --- | --- |
| ![Searching for "sunset at the beach" finds sunset beach photos](.github/images/search.jpg) | ![Trips and events collected as memories](.github/images/memories.jpg) |
| **Photos on a map** | **Edit without changing the original** |
| ![Photos shown on a world map](.github/images/map.jpg) | ![The photo editor with adjustment sliders](.github/images/editor.jpg) |

## Features

- **Find photos**: search by content, place, date or text in the photo; look up plants, animal breeds, landmarks and food; group photos of the same person or pet.
- **Look back**: trips, events and this day in past years become memories that play with music and can be exported as video.
- **Edit**: automatic enhancement, color mixer, filters, object removal, subject cutout, and colorization of old photos. Upscale photos 2x or 4x, or redraw them as anime, 3D or sketch (redrawing needs a dedicated graphics card with at least 6 GB of video memory, and 16 GB of RAM).
- **Organize**: albums, favorites, duplicate detection, a private album, backup, and import from a phone by cable or LocalSend.
- **Make cards**: New Year, birthday and thank-you cards, ready to print.
- **Keep it simple**: if you only want to view and edit photos, choose simple viewing and editing. The other features are hidden and photos aren't analyzed in the background.

Everything is computed on your PC. Some features download an AI model once before first use, and the online map loads map tiles from the internet. The installed version checks GitHub for a new version at most once a day; you can turn this off.

## Links

- [Download, privacy policy and support](https://lanhyde.github.io/smartphoto-site/)
- If SmartPhoto is useful to you, you can [buy me a coffee on GitHub Sponsors](https://github.com/sponsors/lanhyde).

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

Code comments are in Chinese and often refer to `docs/design/*.md`. Those are the author's design notes and are not part of this repository.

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

**[下载（Windows 11）](https://lanhyde.github.io/smartphoto-site/download/zh-Hans.html)**，免费，没有广告。也可以用 winget 安装：`winget install lanhyde.SmartPhoto -s winget`。截图见本页开头。

- **查找**：按照片内容、地点、日期和照片里的文字搜索；识别植物、动物品种、地标和食物；把同一个人或宠物的照片归在一起。
- **回忆**：旅行、活动和那年今天自动整理成回忆，配乐播放，可以导出视频。
- **编辑**：自动增强、混色器、滤镜、擦除杂物、抠出主体、老照片上色，不改动原图。可以将照片放大 2 倍或 4 倍，也可以重新画成动漫、3D 或素描风格（重新画需要显存 6 GB 以上的独立显卡和 16 GB 以上的内存）。
- **整理**：相簿、收藏、查重、私密相册、备份，以及用数据线或 LocalSend 从手机导入。
- **贺卡**：年賀状、生日卡和感谢卡，可以直接打印。
- **简单用途**：只想看图和调色时，可以选「简单看图和调色」，其他功能会隐藏，也不在后台分析照片。

计算都在本机完成。部分功能第一次使用前要下载一次 AI 模型；在线地图会从网络加载地图图块。安装包版每天最多在 GitHub 上检查一次新版本，可以关闭。

- 隐私政策、支持：<https://lanhyde.github.io/smartphoto-site/>
- 界面有 11 种语言（源语言是简体中文），代码注释是中文。
- 觉得好用的话，欢迎在 [GitHub Sponsors](https://github.com/sponsors/lanhyde) 请我喝杯咖啡。

编译要 Windows 11 x64、.NET 10 SDK，以及 Visual Studio 2026（「WinUI 应用程序开发」工作负载）或命令行；模型和配乐用 Git LFS 存放，克隆前先装好。命令见上面的 Building 一节。

代码注释里提到的 `docs/design/*.md` 是作者的设计笔记，不在这个仓库里。

许可证：GPL-3.0（见 `LICENSE`）。应用图标不在这个许可证范围内（见 `ASSETS.md`）；第三方组件各自的许可证见 `Assets/THIRD-PARTY-NOTICES.txt`。
