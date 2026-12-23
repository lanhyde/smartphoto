# 放大细节增强的试验（docs/design/after-release.md 第 1 节，第 0 步）

1. 权重：GitHub `xinntao/Real-ESRGAN` Releases 的 `realesr-general-x4v3.pth`（v0.2.5.0，4,885,111 字节）和 `RealESRGAN_x4plus.pth`（v0.1.0，67,040,989 字节），BSD-3-Clause。
2. 要 `pip install torch onnx onnxruntime-directml numpy pillow`（试验时：torch 2.15 CPU 版、onnxruntime-directml 1.24.4）。
3. `python -I export_sr.py <权重文件夹> <输出文件夹>`：两个模型转 ONNX（opset 17，输入 `input` [1,3,h,w] RGB 0..1，输出 4 倍）。网络结构照 basicsr 的 `srvgg_arch.py`、`rrdbnet_arch.py` 自己写的，不用装 basicsr。
4. `python -I run_sr.py <onnx 文件夹> <照片文件夹> <输出文件夹>`：切 256 的块（边上多取 16）在 DirectML 上跑，和 Lanczos 放大对比，出中间一块的 100% 对照图。
