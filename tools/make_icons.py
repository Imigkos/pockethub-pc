"""Draws PocketHub PC's icons: the app icon (exe, window, taskbar) and the three tray states.

The mark is the handheld launcher's P (app/src/main/res/drawable/ic_pocket_hub.xml in pockethub-stream), lime on the
Midnight tile, with its counter lit teal like a screen: the PC's sibling of the handheld's icon.
Run: python3 tools/make_icons.py  (needs Pillow). Writes into src/PocketHub.Pc.Windows/.
"""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFilter

OUT = Path(__file__).resolve().parent.parent / "src" / "PocketHub.Pc.Windows"
TILE_TOP, TILE_BOTTOM = (0x1C, 0x2A, 0x33), (0x0A, 0x11, 0x18)
LIME, TEAL, GLOW, AMBER, EDGE = (0xD3, 0xF7, 0x79), (0x6F, 0xD8, 0xC4), (0x24, 0x75, 0x69), (0xFF, 0xAA, 0x88), (0x33, 0x44, 0x4E)
SS = 8  # supersampling


def cubic(p0, p1, p2, p3, n=24):
    return [tuple((1 - t) ** 3 * a + 3 * (1 - t) ** 2 * t * b + 3 * (1 - t) * t ** 2 * c + t ** 3 * d
                  for a, b, c, d in zip(p0, p1, p2, p3)) for t in (i / n for i in range(1, n + 1))]


def p_outline():
    # M26,29 h37 c13,0 22,9 22,22 s-9,22 -22,22 h-14 v12 h-23 z
    pts = [(26, 29), (63, 29)]
    pts += cubic((63, 29), (76, 29), (85, 38), (85, 51))
    pts += cubic((85, 51), (85, 64), (76, 73), (63, 73))
    pts += [(49, 73), (49, 85), (26, 85)]
    return pts


def p_counter():
    # M49,46 v10 h13 c3,0 5,-2 5,-5 s-2,-5 -5,-5 z
    pts = [(49, 46), (49, 56), (62, 56)]
    pts += cubic((62, 56), (65, 56), (67, 54), (67, 51), 12)
    pts += cubic((67, 51), (67, 48), (65, 46), (62, 46), 12)
    return pts


def tile(size, badge=None):
    s = size * SS
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    # Small sizes use the whole square so the mark stays as large as possible; big ones get a margin like Windows icons.
    inset = 0 if size <= 24 else round(s * 0.04)
    radius = round(s * (0.22 if size > 24 else 0.2))
    box = (inset, inset, s - inset - 1, s - inset - 1)
    mask = Image.new("L", (s, s), 0)
    ImageDraw.Draw(mask).rounded_rectangle(box, radius, fill=255)
    grad = Image.new("RGB", (s, s))
    gd = ImageDraw.Draw(grad)
    for y in range(s):
        t = y / (s - 1)
        gd.line([(0, y), (s, y)], fill=tuple(round(a + (b - a) * t) for a, b in zip(TILE_TOP, TILE_BOTTOM)))
    img.paste(grad, (0, 0), mask)
    # A soft teal glow behind the P, like the launcher's focus glow. Too fine to read below 32 px.
    if size >= 32:
        glow = Image.new("L", (s, s), 0)
        ImageDraw.Draw(glow).ellipse((s * 0.18, s * 0.22, s * 0.86, s * 0.9), fill=110)
        glow = glow.filter(ImageFilter.GaussianBlur(s * 0.12))
        layer = Image.new("RGBA", (s, s), GLOW + (0,))
        layer.putalpha(Image.composite(glow, Image.new("L", (s, s), 0), mask))
        img = Image.alpha_composite(img, layer)
    d = ImageDraw.Draw(img)
    if size >= 48:
        d.rounded_rectangle(box, radius, outline=EDGE + (255,), width=max(SS, round(s / 128)))
    # The P, scaled from the launcher's 108 grid. Centre it: its box is x 26..85, y 29..85.
    span = 0.66 if size <= 24 else 0.58
    scale = s * span / 59
    ox = s / 2 - 55.5 * scale
    oy = s / 2 - 57 * scale
    tr = lambda pts: [(ox + x * scale, oy + y * scale) for x, y in pts]
    d.polygon(tr(p_outline()), fill=LIME + (255,))
    # Below 32 px the counter would blur shut, so it grows about its centre to stay a readable hole.
    grow = 1.6 if size <= 16 else 1.4 if size <= 24 else 1.0
    counter = [(58 + (x - 58) * grow, 51 + (y - 51) * grow) for x, y in p_counter()]
    d.polygon(tr(counter), fill=TEAL + (255,))
    if badge:
        r = s * (0.21 if size <= 24 else 0.19)
        cx, cy = s - r - s * 0.01, s - r - s * 0.01
        ring = s * (0.11 if size <= 24 else 0.08)
        d.ellipse((cx - r - ring, cy - r - ring, cx + r + ring, cy + r + ring), fill=TILE_BOTTOM + (255,))
        d.ellipse((cx - r, cy - r, cx + r, cy + r), fill=badge + (255,))
    return img.resize((size, size), Image.LANCZOS)


def save_ico(name, sizes, badge=None):
    images = [tile(n, badge) for n in sizes]
    images[-1].save(OUT / name, format="ICO", sizes=[(n, n) for n in sizes], append_images=images[:-1])
    return images


if __name__ == "__main__":
    app = save_ico("app.ico", [16, 20, 24, 32, 40, 48, 64, 128, 256])
    for name, badge in (("tray.ico", None), ("tray-live.ico", LIME), ("tray-alert.ico", AMBER)):
        save_ico(name, [16, 20, 24, 32, 40, 48], badge)
    # A preview sheet for review: every size of each icon on a dark and a light taskbar.
    sheet = Image.new("RGB", (900, 420), (0x20, 0x20, 0x20))
    sheet.paste((0xF3, 0xF3, 0xF3), (0, 210, 900, 420))
    x = 20
    for n in [256, 128, 64, 48, 32, 24, 16]:
        im = tile(n)
        sheet.paste(im, (x, 20), im)
        sheet.paste(im, (x, 230), im)
        x += n + 16
    for i, badge in enumerate((None, LIME, AMBER)):
        for j, n in enumerate((16, 20, 24, 32)):
            im = tile(n, badge)
            sheet.paste(im, (540 + j * 44, 300 + i * 36), im)
            sheet.paste(im, (720 + j * 44, 120 + i * 36), im)
    sheet.save("/tmp/icon-sheet.png")
