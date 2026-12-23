# 修补模型包怎么做出来的（docs/design/retouch.md 第 11 节第 0 步）

1. 下载 `https://huggingface.co/Carve/LaMa-ONNX/resolve/c3c0c9e468934d62e79c329e35d82dd09ff8c444/lama_fp32.onnx`（208,044,816 字节，sha256 `1faef530…68d6`）。
2. 用 ONNX Runtime 常量折叠、固定批次维度（C#，Microsoft.ML.OnnxRuntime 1.24.4）：

   ```csharp
   using var o = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC };
   o.AddFreeDimensionOverrideByName("batch", 1);
   o.OptimizedModelFilePath = "lama_fixed.onnx";
   using var s = new InferenceSession("lama_fp32.onnx", o);
   ```

   折叠以后 DFT 用的 Cos / Sin / Shape / Range 都变成常量。
3. `python fix5d.py lama_fixed.onnx lama.onnx`：144 个 `[64,64] × [1,192,33,64,1]` 的 MatMul 改成 Reshape + 3 维 MatMul + Reshape（DirectML 不认 5 维的 MatMul，报 80070057）。
4. 核对：CPU 结果和原模型逐字节一样；DirectML 和 CPU 每个通道最多差 1。

ONNX 文件每次保存出来字节可能不一样，应用认的是上传到 Hugging Face 的那一份（大小和 sha256 写在 `RetouchModelPackage` 里）。
