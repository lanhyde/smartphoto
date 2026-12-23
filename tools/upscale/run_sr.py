# 放大试验：python -I run_sr.py <onnx 文件夹> <照片文件夹> <输出文件夹>
import sys, os, time, numpy as np, onnxruntime as ort
from PIL import Image, ImageOps, ImageDraw, ImageFont
mdir, sdir, odir = sys.argv[1:4]; os.makedirs(odir, exist_ok=True)
sess = {n: ort.InferenceSession(f"{mdir}/{n}.onnx", providers=["DmlExecutionProvider", "CPUExecutionProvider"]) for n in ["general_x4v3", "x4plus"]}
def upscale(s, img, tile=256, pad=16):
    a = np.asarray(img, np.float32).transpose(2, 0, 1)[None] / 255.0; _, _, h, w = a.shape
    out = np.zeros((1, 3, h * 4, w * 4), np.float32)
    for y in range(0, h, tile):
        for x in range(0, w, tile):
            y0, x0, y1, x1 = max(y - pad, 0), max(x - pad, 0), min(y + tile + pad, h), min(x + tile + pad, w)
            r = s.run(None, {"input": a[:, :, y0:y1, x0:x1]})[0]
            ty, tx = min(tile, h - y), min(tile, w - x)
            out[:, :, y*4:(y+ty)*4, x*4:(x+tx)*4] = r[:, :, (y-y0)*4:(y-y0+ty)*4, (x-x0)*4:(x-x0+tx)*4]
    return Image.fromarray((np.clip(out[0].transpose(1, 2, 0), 0, 1) * 255 + 0.5).astype(np.uint8))
font = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 22)
for f in sorted(os.listdir(sdir)):
    img = ImageOps.exif_transpose(Image.open(f"{sdir}/{f}")).convert("RGB")
    res = {"Lanczos 放大": img.resize((img.width * 4, img.height * 4), Image.LANCZOS)}
    times = {}
    for n, s in sess.items():
        upscale(s, img.crop((0, 0, 64, 64)))  # 预热
        t = time.time(); res[n] = upscale(s, img); times[n] = time.time() - t
    # 局部 100%：取中间 160×160 → 640×640
    cx, cy = img.width // 2, img.height // 2; box = (cx*4 - 320, cy*4 - 320, cx*4 + 320, cy*4 + 320)
    sheet = Image.new("RGB", (640 * 3 + 40, 640 + 50), "white"); d = ImageDraw.Draw(sheet)
    for i, (k, v) in enumerate(res.items()):
        sheet.paste(v.crop(box), (i * 660, 50))
        d.text((i * 660, 10), k + (f"  {times[k]:.1f} 秒" if k in times else ""), fill="black", font=font)
    sheet.save(f"{odir}/sr_{os.path.splitext(f)[0]}.jpg", quality=90)
    print(f, img.size, {k: round(v, 2) for k, v in times.items()})
