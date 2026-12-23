# DCT-Net .pb → ONNX，并和 TensorFlow 的结果比：python convert.py <模型文件夹> <输出文件夹> <一张照片>
import sys, os, subprocess, numpy as np, cv2, onnxruntime as ort, tensorflow as tf
tf1 = tf.compat.v1; tf1.disable_eager_execution()
mdir, odir, photo = sys.argv[1:4]; os.makedirs(odir, exist_ok=True)
img = cv2.imread(photo); img = cv2.resize(img, (720, 960)).astype(np.float32)  # BGR, 16 的倍数
for style in ["anime", "3d", "handdrawn", "sketch", "artstyle"]:
    for part in ["bg", "h"]:
        pb, onx = f"{mdir}/{style}/cartoon_{part}.pb", f"{odir}/{style}_{part}.onnx"
        r = subprocess.run([sys.executable, "-m", "tf2onnx.convert", "--graphdef", pb, "--inputs", "input_image:0", "--outputs", "output_image:0",
                            "--opset", "17", "--output", onx], capture_output=True, text=True)
        if r.returncode: print(style, part, "convert FAILED", r.stderr[-300:]); continue
        x = img if part == "bg" else cv2.resize(img, (288, 288))
        g = tf1.Graph()
        with g.as_default():
            gd = tf1.GraphDef(); gd.ParseFromString(open(pb, "rb").read()); tf1.import_graph_def(gd, name="m")
        ref = tf1.Session(graph=g).run("m/output_image:0", {"m/input_image:0": x})
        s = ort.InferenceSession(onx, providers=["DmlExecutionProvider", "CPUExecutionProvider"])
        name = s.get_inputs()[0].name
        out = s.run(None, {name: x})[0]
        print(style, part, "in", s.get_inputs()[0].shape, "out", out.shape, "range", round(float(ref.min()), 1), round(float(ref.max()), 1),
              "max diff", round(float(np.abs(out - ref).max()), 2), "MB", round(os.path.getsize(onx) / 1e6, 1), flush=True)
