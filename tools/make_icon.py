# -*- coding: utf-8 -*-
"""妄想天使下载器图标 v2：光环 + 羽翼（分层羽毛）+ 四芒星。"""
import os, math
from PIL import Image, ImageDraw, ImageFilter

OUT = r"E:\公网文件站\tools\icon_build"
os.makedirs(OUT, exist_ok=True)
S = 2048

def lerp(a, b, t):
    return tuple(int(round(a[i] + (b[i] - a[i]) * t)) for i in range(3))

def vgrad(size, top, bottom):
    img = Image.new("RGBA", (size, size))
    d = ImageDraw.Draw(img)
    for y in range(size):
        d.line([(0, y), (size, y)], fill=lerp(top, bottom, y / (size - 1)) + (255,))
    return img

def radial(size, cx, cy, r, c_in, c_out, a_out=255):
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    px = img.load()
    for y in range(size):
        for x in range(size):
            d = min(1.0, math.hypot(x - cx, y - cy) / r)
            c = lerp(c_in, c_out, d)
            img.putpixel((x, y), c + (int(255 + (a_out - 255) * d),))
    return img

def feather(cx, cy, length, width, angle_deg, n=80):
    a, b = length / 2.0, width / 2.0
    ang = math.radians(angle_deg)
    ca, sa = math.cos(ang), math.sin(ang)
    pts = []
    for i in range(n + 1):
        t = 2 * math.pi * i / n
        x, y = a * math.cos(t), b * math.sin(t)
        pts.append((cx + x * ca - y * sa, cy + x * sa + y * ca))
    return pts

def star4(cx, cy, r_out, r_in=0.34, rot=-math.pi / 2):
    pts = []
    for i in range(8):
        r = r_out if i % 2 == 0 else r_out * r_in
        a = rot + i * math.pi / 4
        pts.append((cx + math.cos(a) * r, cy + math.sin(a) * r))
    return pts

def u(v):        # 64 网格 -> 画布
    return v * S / 64.0

# ── 背景 ──
bg = radial(S, S * 0.5, S * 0.40, S * 0.90, (48, 22, 74), (14, 7, 22))
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([S*0.02, S*0.02, S*0.98, S*0.98], radius=int(S*0.22), fill=255)
base = Image.new("RGBA", (S, S), (0, 0, 0, 0))
base.paste(bg, (0, 0), mask)

# ── 羽翼：每侧 4 根羽毛，由内向外展开 ──
wing_end, wing_beg = (255, 214, 240), (176, 138, 255)
for side in (-1, 1):
    for i in range(4):
        t = i / 3.0
        length = u(15.0 - 2.2 * t) * 1.25
        width = u(5.0 - 1.2 * t)
        ang = -20 - 16 * t if side > 0 else 180 + 20 + 16 * t
        # 根在中心偏上，越外向越靠下
        cx = S * 0.5 + side * u(3.2 + 3.4 * t)
        cy = u(31.8 + 3.4 * t)
        poly = feather(cx, cy, length * (1.15 if side > 0 else 1.0), width * 1.5, ang)
        pm = Image.new("L", (S, S), 0)
        ImageDraw.Draw(pm).polygon(poly, fill=255)
        col = lerp(wing_end, wing_beg, t)
        wl = Image.new("RGBA", (S, S), col + (250,))
        base.alpha_composite(Image.composite(wl, Image.new("RGBA", (S, S), (0, 0, 0, 0)), pm))

# ── 星屑 ──
d = ImageDraw.Draw(base)
for (x, y, r, al) in [(13.0, 21.0, 1.35, 230), (51.0, 24.0, 1.1, 200), (18.5, 47.5, 0.95, 180), (47.0, 46.5, 1.25, 210)]:
    d.polygon(star4(u(x), u(y), u(r)), fill=(255, 244, 252, al))

# ── 光环 ──
halo_box = [u(20.0), u(11.2), u(44.0), u(19.0)]
hg = Image.new("RGBA", (S, S), (0, 0, 0, 0))
ImageDraw.Draw(hg).ellipse([halo_box[0]-u(0.9), halo_box[1]-u(0.9), halo_box[2]+u(0.9), halo_box[3]+u(0.9)],
                           outline=(255, 214, 120, 190), width=int(u(2.6)))
base.alpha_composite(hg.filter(ImageFilter.GaussianBlur(u(0.55))))
d = ImageDraw.Draw(base)
d.ellipse(halo_box, outline=(255, 226, 152, 255), width=int(u(2.1)))
d.ellipse([halo_box[0]+u(0.6), halo_box[1]+u(0.35), halo_box[2]-u(0.6), halo_box[3]-u(0.35)],
          outline=(255, 246, 214, 120), width=int(u(0.7)))

# ── 中央四芒星 ──
cx, cy = u(32), u(33.8)
sg = Image.new("RGBA", (S, S), (0, 0, 0, 0))
ImageDraw.Draw(sg).polygon(star4(cx, cy, u(10.2)), fill=(255, 236, 250, 150))
base.alpha_composite(sg.filter(ImageFilter.GaussianBlur(u(0.9))))
d = ImageDraw.Draw(base)
d.polygon(star4(cx, cy, u(9.2), 0.33), fill=(255, 249, 253, 255))
d.ellipse([cx - u(2.0), cy - u(2.0), cx + u(2.0), cy + u(2.0)], fill=(255, 121, 200, 255))
d.ellipse([cx - u(1.15), cy - u(1.15), cx + u(1.15), cy + u(1.15)], fill=(255, 214, 240, 255))

master = base.resize((1024, 1024), Image.LANCZOS)
master.save(os.path.join(OUT, "icon_1024.png"))
master.save(os.path.join(OUT, "app.ico"), format="ICO",
            sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
for name, px in {"mdpi": 48, "hdpi": 72, "xhdpi": 96, "xxhdpi": 144, "xxxhdpi": 192}.items():
    p = os.path.join(OUT, "mipmap-%s" % name)
    os.makedirs(p, exist_ok=True)
    master.resize((px, px), Image.LANCZOS).save(os.path.join(p, "ic_launcher.png"))
print("done")
