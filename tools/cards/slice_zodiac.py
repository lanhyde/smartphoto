# 贺卡第 2 步：把 12 生肖的整张图（4 列 × 3 行）切成一只一只的透明 PNG（docs/design/greeting-cards.md 第 12 节）。
#
# python slice_zodiac.py <剪纸.png> <水墨.png> <输出文件夹>
#   剪纸：本来就是透明背景，按格子切、裁掉四周的空白。
#   水墨：白底（≈253）。按「和白色差多少」算透明度，再把颜色从白底上还原出来（unpremultiply），
#         这样墨色和红花放在任何底色上都对；接近白色的纸纹变成全透明。
# 输出：<输出>/papercut/<名字>.png、<输出>/ink/<名字>.png，再加一张对照用的 contact.png。
import sys, os
import numpy as np
from PIL import Image

NAMES = ["rat", "ox", "tiger", "rabbit", "dragon", "snake", "horse", "goat", "monkey", "rooster", "dog", "pig"]
PAD = 8


def best_cut(profile, nominal, window):
    """在 nominal 前后 window 像素里找墨最少的那一行 / 列（格子不是正好均分的，有的尾巴会伸过均分线）。"""
    lo, hi = max(int(nominal - window), 1), min(int(nominal + window), len(profile) - 1)
    return lo + int(np.argmin(profile[lo:hi]))


def cells(rgba):
    a = (rgba[:, :, 3] > 40).astype(np.int64)
    h, w = a.shape
    rows = [0] + [best_cut(a.sum(axis=1), h * k / 3, h / 10) for k in (1, 2)] + [h]
    i = 0
    for r in range(3):
        y0, y1 = rows[r], rows[r + 1]
        band = a[y0:y1]
        cols = [0] + [best_cut(band.sum(axis=0), w * k / 4, w / 12) for k in (1, 2, 3)] + [w]
        for c in range(4):
            yield NAMES[i], cols[c], y0, cols[c + 1], y1
            i += 1


def crop_to_alpha(rgba, threshold=8):
    a = rgba[:, :, 3]
    ys, xs = np.nonzero(a > threshold)
    if len(xs) == 0:
        return rgba
    x0, x1 = max(xs.min() - PAD, 0), min(xs.max() + PAD + 1, rgba.shape[1])
    y0, y1 = max(ys.min() - PAD, 0), min(ys.max() + PAD + 1, rgba.shape[0])
    return rgba[y0:y1, x0:x1]


def border_ink(rgba, x0, y0, x1, y1):
    """格子边上有没有东西（切到了别的生肖）：返回边上不透明像素的个数。"""
    a = rgba[:, :, 3] > 40
    n = 0
    if x0 > 0: n += a[y0:y1, x0].sum()
    if x1 < rgba.shape[1]: n += a[y0:y1, x1 - 1].sum()
    if y0 > 0: n += a[y0, x0:x1].sum()
    if y1 < rgba.shape[0]: n += a[y1 - 1, x0:x1].sum()
    return int(n)


def ink_to_rgba(rgb):
    """白底 → 透明。alpha = 和白色最远的那个通道差多少（归一化），颜色 = (像素 - (1-alpha)·白) / alpha。"""
    f = rgb.astype(np.float64) / 255.0
    white = 253 / 255.0
    dist = np.clip((white - f) / white, 0, 1)          # 每个通道离白色多远
    alpha = dist.max(axis=2)
    alpha = np.clip((alpha - 0.03) / 0.97, 0, 1)        # 纸上很淡的纹理去掉
    a = np.maximum(alpha, 1e-6)[:, :, None]
    color = (f - (1 - a) * white) / a
    color = np.clip(color, 0, 1)
    out = np.dstack([color, alpha])
    return (out * 255 + 0.5).astype(np.uint8)


def main():
    papercut, ink, out = sys.argv[1], sys.argv[2], sys.argv[3]
    sheets = {
        "papercut": np.array(Image.open(papercut).convert("RGBA")),
        "ink": ink_to_rgba(np.array(Image.open(ink).convert("RGB"))),
    }
    contact = []
    for style, rgba in sheets.items():
        os.makedirs(os.path.join(out, style), exist_ok=True)
        h, w = rgba.shape[:2]
        row = []
        for name, x0, y0, x1, y1 in cells(rgba):
            edge = border_ink(rgba, x0, y0, x1, y1)
            piece = crop_to_alpha(rgba[y0:y1, x0:x1])
            Image.fromarray(piece).save(os.path.join(out, style, name + ".png"), optimize=True)
            print(f"{style:8} {name:8} {piece.shape[1]}x{piece.shape[0]}  edge={edge}")
            row.append(piece)
        contact.append(row)
    # 对照图：每只放在 200×200 的格子里，底色浅米色（看透明边对不对）
    sheet = Image.new("RGBA", (12 * 200, 2 * 200), (240, 232, 214, 255))
    for r, row in enumerate(contact):
        for c, piece in enumerate(row):
            im = Image.fromarray(piece)
            im.thumbnail((190, 190))
            sheet.alpha_composite(im, (c * 200 + (200 - im.width) // 2, r * 200 + (200 - im.height) // 2))
    sheet.save(os.path.join(out, "contact.png"))


if __name__ == "__main__":
    main()
