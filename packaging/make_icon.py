import sys
from PIL import Image, ImageDraw

ACC = (0x5A, 0xA9, 0xE6, 255)
WHITE = (0xF2, 0xF2, 0xF0, 255)
YEL = (0xFF, 0xD8, 0x4D, 255)
TOP = (0x22, 0x31, 0x3F)
BOT = (0x14, 0x16, 0x1A)

def rounded_triangle(d, pts, r, fill, S):
    # draw a triangle with rounded corners: polygon shrunk + circles at corners
    import math
    cx = sum(p[0] for p in pts) / 3; cy = sum(p[1] for p in pts) / 3
    inner = []
    for (x, y) in pts:
        dx, dy = cx - x, cy - y
        L = math.hypot(dx, dy)
        k = r * 2.0 / L
        inner.append((x + dx * k, y + dy * k))
    d.polygon(inner, fill=fill)
    # thicken edges by stroking with round joins
    d.line(inner + [inner[0]], fill=fill, width=int(r * 2), joint="curve")
    for (x, y) in inner:
        d.ellipse([x - r, y - r, x + r, y + r], fill=fill)

def draw(size, detail):
    S = 1024
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    # background tile with vertical gradient
    grad = Image.new("RGBA", (S, S))
    gd = ImageDraw.Draw(grad)
    for y in range(S):
        t = y / (S - 1)
        c = tuple(int(TOP[i] * (1 - t) + BOT[i] * t) for i in range(3)) + (255,)
        gd.line([(0, y), (S, y)], fill=c)
    mask = Image.new("L", (S, S), 0)
    pad = 24 if detail else 0
    ImageDraw.Draw(mask).rounded_rectangle([pad, pad, S - pad, S - pad], radius=int(S * 0.22), fill=255)
    img.paste(grad if detail else Image.new("RGBA", (S, S), (0x1B, 0x22, 0x2C, 255)), (0, 0), mask)
    d = ImageDraw.Draw(img)
    if detail:
        # subtle top highlight
        hl = Image.new("RGBA", (S, S), (0, 0, 0, 0))
        ImageDraw.Draw(hl).rounded_rectangle([pad + 6, pad + 6, S - pad - 6, S // 2], radius=int(S * 0.2), fill=(255, 255, 255, 0))
        img.alpha_composite(hl)
        d = ImageDraw.Draw(img)
    # play triangle (upper part)
    if detail:
        tri = [(390, 190), (390, 560), (700, 375)]
        r = 46
    else:
        tri = [(360, 150), (360, 580), (730, 365)]
        r = 50
    rounded_triangle(d, tri, r, ACC, S)
    # subtitle bars: white (EN) above yellow (KO)
    if detail:
        d.rounded_rectangle([200, 660, 824, 740], radius=40, fill=WHITE)
        d.rounded_rectangle([290, 785, 734, 865], radius=40, fill=YEL)
    else:
        d.rounded_rectangle([170, 650, 854, 760], radius=55, fill=WHITE)
        d.rounded_rectangle([260, 800, 764, 910], radius=55, fill=YEL)
    return img.resize((size, size), Image.LANCZOS)

out_ico, out_png = sys.argv[1], sys.argv[2]
sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
imgs = [draw(s, s >= 32) for s in sizes]
imgs[-1].save(out_ico, format="ICO", sizes=[(s, s) for s in sizes], append_images=imgs[:-1])
# preview: 256, 32, 16 (and 4x zoom of the small ones) on the app background
prev = Image.new("RGBA", (256 + 32 + 16 + 128 + 64 + 120, 280), (0x14, 0x16, 0x1A, 255))
x = 10
prev.alpha_composite(imgs[-1], (x, 12)); x += 256 + 20
prev.alpha_composite(imgs[3], (x, 124)); x += 32 + 20
prev.alpha_composite(imgs[0], (x, 132)); x += 16 + 20
prev.alpha_composite(imgs[3].resize((128, 128), Image.NEAREST), (x, 76)); x += 128 + 14
prev.alpha_composite(imgs[0].resize((64, 64), Image.NEAREST), (x, 108))
prev.save(out_png)
print("ok")
