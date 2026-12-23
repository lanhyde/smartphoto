# DCT-Net 卡通试验（原版 TensorFlow 流程）：python run_toon.py <DCT-Net 代码文件夹> <模型文件夹> <照片文件夹> <输出文件夹>
import sys, os, time
code, mdir, sdir, odir = sys.argv[1:5]; sys.path.insert(0, code); os.makedirs(odir, exist_ok=True)
import numpy as np, cv2
from PIL import Image, ImageOps, ImageDraw, ImageFont
import source.cartoonize as C
STYLES = [("anime", "cartoon_anime"), ("3d", "cartoon"), ("handdrawn", "cartoon"), ("sketch", "cartoon"), ("artstyle", "cartoon")]
tf1 = C.tf
class Toon(C.Cartoonizer):
    def load_sess(s, model_path, name):  # 每个模型自己的图（原版都导入默认图，同名张量总是拿到第一个风格的）
        g = tf1.Graph()
        with g.as_default():
            gd = tf1.GraphDef(); gd.ParseFromString(open(model_path, "rb").read()); tf1.import_graph_def(gd, name=name)
        return tf1.Session(graph=g)
    def __init__(s, facer_dir, style_dir, prefix):
        s.facer = C.FaceAna(facer_dir)
        s.sess_head = s.load_sess(f"{style_dir}/{prefix}_h.pb", "model_head")
        s.sess_bg = s.load_sess(f"{style_dir}/{prefix}_bg.pb", "model_bg")
        s.box_width = 288
        m = cv2.resize(cv2.imread(f"{facer_dir}/alpha.jpg"), (288, 288), interpolation=cv2.INTER_AREA)
        s.global_mask = cv2.cvtColor(m, cv2.COLOR_BGR2GRAY).astype(np.float32) / 255.0
models = {k: Toon(f"{mdir}/anime", f"{mdir}/{k}", p) for k, p in STYLES}
font = ImageFont.truetype("C:/Windows/Fonts/msyh.ttc", 20)
W = 420
for f in sorted(os.listdir(sdir)):
    img = np.asarray(ImageOps.exif_transpose(Image.open(f"{sdir}/{f}")).convert("RGB"))
    small = C.utils.resize_size(img, size=720)
    tiles = [("原图", Image.fromarray(small))]
    for k, m in models.items():
        t = time.time(); r = m.cartoonize(small); dt = time.time() - t
        tiles.append((f"{k}  {dt:.1f} 秒", Image.fromarray(np.clip(r, 0, 255).astype(np.uint8)[:, :, ::-1])))
    h = int(W * small.shape[0] / small.shape[1])
    sheet = Image.new("RGB", (W * 3 + 20, (h + 34) * 2), "white"); d = ImageDraw.Draw(sheet)
    for i, (label, im) in enumerate(tiles):
        x, y = (i % 3) * (W + 10), (i // 3) * (h + 34)
        sheet.paste(im.resize((W, h), Image.LANCZOS), (x, y + 30)); d.text((x, y + 4), label, fill="black", font=font)
    sheet.save(f"{odir}/toon_{os.path.splitext(f)[0]}.jpg", quality=88)
    print(f, small.shape, flush=True)
