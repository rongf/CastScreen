"""生成 CastScreen 图标：蓝色圆角方块 + 白色屏幕 + 投屏信号弧线。
用法：python tools/make-icon.py  （输出 src/CastScreen/Assets/app.ico 和 app.png）"""
from PIL import Image, ImageDraw
import os

S = 1024
img = Image.new("RGBA", (S, S), (0, 0, 0, 0))

# 背景：竖向渐变的圆角方块
grad = Image.new("RGBA", (S, S))
gd = ImageDraw.Draw(grad)
top, bottom = (59, 130, 246), (29, 78, 216)
for y in range(S):
    t = y / (S - 1)
    gd.line([(0, y), (S, y)], fill=tuple(int(top[i] + (bottom[i] - top[i]) * t) for i in range(3)) + (255,))
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([40, 40, S - 40, S - 40], radius=220, fill=255)
img.paste(grad, (0, 0), mask)

d = ImageDraw.Draw(img)
white = (255, 255, 255, 255)
# 屏幕外框
x0, y0, x1, y1 = 190, 230, 834, 690
d.rounded_rectangle([x0, y0, x1, y1], radius=56, outline=white, width=58)
# 底座
d.rounded_rectangle([432, 730, 592, 770], radius=20, fill=white)
d.rounded_rectangle([352, 770, 672, 818], radius=24, fill=white)

# 投屏信号：屏幕左下角的同心弧 + 圆点
cx, cy = x0 + 120, y1 - 110
d.ellipse([cx - 34, cy - 34, cx + 34, cy + 34], fill=white)
for r, w in [(130, 50), (240, 50)]:
    d.arc([cx - r, cy - r, cx + r, cy + r], start=270, end=360, fill=white, width=w)

out = os.path.join(os.path.dirname(__file__), "..", "src", "CastScreen", "Assets")
img.resize((256, 256), Image.LANCZOS).save(os.path.join(out, "app.png"))
img.save(os.path.join(out, "app.ico"), sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
print("ok")
