# 抠图模型怎么做出来的（docs/design/subject-cutout.md 第 15 节第 0 步）

1. 下载 `https://huggingface.co/onnx-community/BiRefNet_lite-ONNX/resolve/de15b22ba131738a16dff04aab8bdf8dc32e3ac1/onnx/model.onnx`（224,005,088 字节，sha256 `5600024376f572a557870a5eb0afb1e5961636bef4e1e22132025467d0f03333`，MIT）。
2. 跑一遍 ONNX 形状推断，把每个张量的形状存成 pickle（`{名字: [维度...]}`，`onnx.shape_inference.infer_shapes` 以后读 `value_info` 和 `output`）。
3. `python fixdeform.py model.onnx shapes.pkl fixed.onnx`：20 个导出成 im2col + GatherND 的可变形卷积改成按卷积核一行一行地 GridSample + 1×1 卷积（DirectML 上从 12.5 秒到 0.26 秒）。
4. `python w16.py fixed.onnx birefnet_lite.onnx`：权重存 fp16、加载时 Cast 回 fp32。
5. 核对：和原模型在 CPU 上比，透明度（sigmoid 以后）最大差 0.018。

要 `pip install onnx numpy`（onnx 1.23.2）。ONNX 文件每次保存出来字节可能不一样，应用认的是上传到 Hugging Face 的那一份。
