# 卡通化

`get-sdcli.ps1`：下载卡通化用的计算程序（stable-diffusion.cpp，MIT），编译安装包时自动运行。平时编译前跑一次就行：

```
powershell -ExecutionPolicy Bypass -File tools\cartoon\get-sdcli.ps1
```

下面是更早的试验，应用里没有用。

# AI 卡通（DCT-Net）的试验（docs/design/after-release.md 第 2.2 节，第 0 步）

1. 模型：ModelScope `damo/cv_unet_person-image-cartoon{,-3d,-handdrawn,-sketch,-artstyle}_compound-models` 的 `cartoon_h.pb`（人脸）和 `cartoon_bg.pb`（整张图），每个 5.9 MB，Apache-2.0；找脸用同一处的 `detector.pb`、`keypoints.pb`，脸的融合用 `alpha.jpg`。
2. 代码：GitHub `menyifang/DCT-Net`（Apache-2.0）的 `source/`。改两处才能跑：`facelib/LK/lk.py` 里 `from modelscope...config` 改成 `from ..config`；`np.int` / `np.float` 改成 `int` / `float`（新版 numpy 没有了）。
3. 要 `pip install tensorflow-cpu tf2onnx onnx onnxruntime-directml easydict opencv-python pillow`。
4. `python run_toon.py <DCT-Net 代码> <模型文件夹> <照片文件夹> <输出文件夹>`：5 种风格的对照图。原版把每个模型都导入默认图，多个风格一起用时拿到的都是第一个，这里每个模型一个图。
5. `python convert.py <模型文件夹> <输出文件夹> <一张照片>`：tf2onnx 转 ONNX（opset 17）并和 TensorFlow 比。输入 [h,w,3] float32 BGR 0..255（h、w 是 16 的倍数），输出 uint8 BGR。
