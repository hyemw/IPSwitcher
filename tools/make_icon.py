"""Generate src/IPSwitcher.ico (blue rounded square, white swap arrows)."""
from PIL import Image, ImageDraw
import os

S = 1024
img = Image.new('RGBA', (S, S), (0, 0, 0, 0))
grad = Image.new('RGBA', (S, S))
gd = ImageDraw.Draw(grad)
top, bot = (26, 115, 232), (0, 150, 199)
for y in range(S):
    t = y / S
    gd.line([(0, y), (S, y)],
            fill=tuple(int(top[i] + (bot[i] - top[i]) * t) for i in range(3)) + (255,))
mask = Image.new('L', (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([8, 8, S - 8, S - 8], radius=225, fill=255)
img.paste(grad, (0, 0), mask)
d = ImageDraw.Draw(img)
W = (255, 255, 255, 255)
lw = 105
y1, x0, x1 = 380, 250, 700
d.line([(x0, y1), (x1, y1)], fill=W, width=lw)
d.polygon([(x1 - 10, y1 - 150), (x1 + 150, y1), (x1 - 10, y1 + 150)], fill=W)
y2 = 650
d.line([(S - x0, y2), (S - x1, y2)], fill=W, width=lw)
d.polygon([(S - x1 + 10, y2 - 150), (S - x1 - 150, y2), (S - x1 + 10, y2 + 150)], fill=W)
for cx, cy in [(x0, y1), (S - x0, y2)]:
    d.ellipse([cx - lw // 2, cy - lw // 2, cx + lw // 2, cy + lw // 2], fill=W)

out = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'src', 'IPSwitcher.ico')
sizes = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)]
img.save(out, format='ICO', sizes=sizes)
print('icon written to', out)
