# 上色模型包怎么做出来的（docs/design/colorize.md 第 11 节第 0 步）

1. 权重：`https://huggingface.co/piddnad/DDColor-models` 的 `ddcolor_paper_tiny.pth`（220,393,145 字节）、`ddcolor_modelscope.pth`（911,950,059 字节），Apache-2.0。
2. 代码：`git clone https://github.com/piddnad/DDColor`（提交 `2adb63f`）。
3. `python -I export_ddcolor.py <DDColor 仓库> <权重文件夹> <输出文件夹>`：输入 `input` [1,3,512,512]（灰度转回的 RGB，0..1），输出 `ab` [1,2,512,512]（Lab 的 a、b）。opset 17，不用 onnxsim。
4. `python ../cutout/w16.py ddcolor_large.onnx ddcolor.onnx`（应用只用 DDColor-L，2026-12-10 定的）：权重存 fp16、加载时 Cast 回 fp32（直接转 fp16 的模型 DirectML 加载报 80070057）。
5. 核对：DirectML 和 CPU 每个 ab 最多差 0.015；w16 和 fp32 最多差 1.2（ab 的范围是 ±128，看不出来）。

预处理和合成照 DDColor 自己的 `ddcolor/pipeline.py`：缩到 512 → 取 L → 只有 L 的 Lab 转回 RGB 喂给模型；输出的 ab 放大回原尺寸，和原图的 L 合起来。
