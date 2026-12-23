# 宛名面邮编格子的 A4 试印样张（docs/design/card-address.md 第 3 节，草案数值）。
# 按「实际大小」打印，剪下来叠在明信片上对着光看。数值量过真明信片以后改这里和宛名面模板。
#
#     python -I postal_sample.py <输出路径（不带扩展名）>   → .png 和 .pdf（300 dpi）
import sys
from PIL import Image, ImageDraw, ImageFont
DPI = 300
mm = lambda v: round(v * DPI / 25.4)
W, H = 210, 297
img = Image.new("RGB", (mm(W), mm(H)), "white")
g = ImageDraw.Draw(img)
F = lambda size_mm, path="C:/Windows/Fonts/msyh.ttc": ImageFont.truetype(path, mm(size_mm))
digit = F(5.0, "C:/Windows/Fonts/arial.ttf")
small, label = F(2.2), F(3.0)
ox, oy = (W - 100) / 2, 40  # 明信片左上角在纸上的位置
def P(x, y): return (mm(ox + x), mm(oy + y))
# 明信片外框（灰色细线）+ 裁切线
g.rectangle([P(0, 0), P(100, 148)], outline=(170, 170, 170), width=2)
for (x, y, dx, dy) in [(0,0,-1,0),(0,0,0,-1),(100,0,1,0),(100,0,0,-1),(0,148,-1,0),(0,148,0,1),(100,148,1,0),(100,148,0,1)]:
    a = P(x + dx * 2, y + dy * 2); b = P(x + dx * 8, y + dy * 8)
    g.line([a, b], fill="black", width=2)
# 收件人邮编格子：上端 12 mm，宽 5.7 高 8，前 3 格间距 7.0、后 4 格 6.8，最后一格右边离右端 8.1 mm
xs = [44.0, 51.0, 58.0, 65.8, 72.6, 79.4, 86.2]
for i, x in enumerate(xs):
    g.rectangle([P(x, 12), P(x + 5.7, 20)], outline=(220, 60, 60), width=3)
    c = P(x + 2.85, 16)
    g.text(c, "1234567"[i], font=digit, fill="black", anchor="mm")
# 邮票位置（左上，参考）
g.rectangle([P(5, 5), P(27, 32)], outline=(200, 200, 200), width=1)
g.text(P(16, 18.5), "切手", font=small, fill=(150, 150, 150), anchor="mm")
# 尺寸标注
g.text(P(50, 38), "上端 12.0 mm · 格子 5.7×8.0 mm · 间距 7.0 / 6.8 mm · 最后一格离右端 8.1 mm（草案）", font=small, fill=(90, 90, 90), anchor="mm")
g.text(P(50, 74), "宛名面（竖放，邮票在左上）", font=label, fill=(150, 150, 150), anchor="mm")
g.text(P(50, 80), "100 × 148 mm", font=label, fill=(150, 150, 150), anchor="mm")
# 标尺：检查打印有没有缩放
ry = oy + 148 + 20
g.line([(mm(ox), mm(ry)), (mm(ox + 100), mm(ry))], fill="black", width=2)
for k in range(0, 101):
    h = 4 if k % 10 == 0 else (2.5 if k % 5 == 0 else 1.5)
    g.line([(mm(ox + k), mm(ry)), (mm(ox + k), mm(ry - h))], fill="black", width=1)
    if k % 10 == 0: g.text((mm(ox + k), mm(ry + 1.5)), str(k), font=small, fill="black", anchor="mt")
g.text((mm(W / 2), mm(ry + 7)), "这条尺正好 100 mm（打印时选「实际大小 / 100%」，不要「适合页面」）", font=small, fill="black", anchor="mt")
g.text((mm(W / 2), mm(15)), "SmartPhoto 宛名面 邮编格子试印（草案数值）", font=label, fill="black", anchor="mm")
g.text((mm(W / 2), mm(22)), "沿裁切线剪下，叠在明信片宛名面上对着光看：数字应该落在红格子正中", font=small, fill=(60, 60, 60), anchor="mm")
img.save(sys.argv[1] + ".png", dpi=(DPI, DPI))
img.save(sys.argv[1] + ".pdf", resolution=DPI)
print("ok", img.size)
