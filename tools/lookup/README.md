# 视觉查询的名字表

设计：`docs/design/visual-lookup.md` 第 4 节。产物：`Assets/lookup/labels.bin.gz`（打包进应用）。

## 两步

1. **取数据**（要联网，只发通用查询）：

   ```
   python fetch_wikidata.py            # cache/ 里已有的不重下
   python fetch_wikidata.py --refresh  # 全部重下
   ```

   - 用 QLever 的 Wikidata 镜像（`qlever.dev`；官方的 query.wikidata.org 常常限流）。数据是 CC0。
   - 查询只有「哪些是狗的品种 / 鸟的物种 / 日本的寺庙……」这种，不带照片、位置或用户的任何信息。
   - 补充：`extras.tsv`（按英文名补 Wikidata 里有、查询漏掉的）、`manual.tsv`（手写的，Wikidata 没有单独一项的，比如「奶牛猫」）。
   - 结果写到 `items.json`（提交进仓库）。

2. **算特征、打包**（不联网，要场景搜索的模型包；CPU 上约 10 分钟）：

   ```
   $env:SMARTPHOTO_LOOKUP_BUILD = "1"
   $env:SMARTPHOTO_SCENE_MODELS = "<LocalState>\scene-models"
   dotnet test SmartPhoto.Tests -c Release --filter FullyQualifiedName~LookupTableBuild
   ```

   句子的写法在 `SmartPhoto.Core/Lookup/LabelPrompts.cs`。改了 items.json、句子或模型，都要把
   `SmartPhoto.Tests/LookupTableBuild.cs` 里的 `TableVersion` 加一（标签按版本重认）。
