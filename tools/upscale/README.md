# 放大细节增强的试验（docs/design/after-release.md 第 1 节，第 0 步）

1. 权重：GitHub `xinntao/Real-ESRGAN` Releases 的 `realesr-general-x4v3.pth`（v0.2.5.0，4,885,111 字节）和 `RealESRGAN_x4plus.pth`（v0.1.0，67,040,989 字节），BSD-3-Clause。
2. 要 `pip install torch onnx onnxruntime-directml numpy pillow`（试验时：torch 2.15 CPU 版、onnxruntime-directml 1.24.4）。
3. `python -I export_sr.py <权重文件夹> <输出文件夹>`：两个模型转 ONNX（opset 17，输入 `input` [1,3,h,w] RGB 0..1，输出 4 倍）。网络结构照 basicsr 的 `srvgg_arch.py`、`rrdbnet_arch.py` 自己写的，不用装 basicsr。
4. `python -I run_sr.py <onnx 文件夹> <照片文件夹> <输出文件夹>`：切 256 的块（边上多取 16）在 DirectML 上跑，和 Lanczos 放大对比，出中间一块的 100% 对照图。

## 应用里用的模型（docs/design/upscale.md）

1. 权重：GitHub `xinntao/Real-ESRGAN` Releases v0.2.5.0 的 `realesr-general-x4v3.pth`（4,885,111 字节，sha256 `8dc7edb9ac80ccdc30c3a5dca6616509367f05fbc184ad95b731f05bece96292`），BSD-3-Clause。
2. `pip install torch onnx`（用的是 torch 2.16.0 CPU 版）。
3. `python -I export_model.py realesr-general-x4v3.pth ../../Assets/models/realesr_general_x4v3.onnx`：opset 17，输入 `input` [1,3,320,320]（RGB，0..1），输出 `output` [1,3,1280,1280]。
4. 把打印出来的大小和 sha256 写进 `Assets/models/models.json`；清单的 `version` 不要动（改了会重做人物识别）。
