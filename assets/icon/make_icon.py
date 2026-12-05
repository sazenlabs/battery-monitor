"""Draws the app icon (window, taskbar, exe): a white battery glyph, 70 % full, on a dark-green rounded tile.
Run: python assets/icon/make_icon.py  -> src/BatteryMonitor.Tray/app.ico"""
from pathlib import Path
from PIL import Image, ImageDraw

GREEN = (45, 106, 79, 255)      # --credit
WHITE = (255, 255, 255, 255)
LEAF = (183, 228, 199, 255)     # light green fill

def draw(n):
    S = 4 * n                   # supersample, then shrink
    im = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    u = S / 32
    d.rounded_rectangle([0, 0, S - 1, S - 1], radius=6 * u, fill=GREEN)
    # battery body, nub and fill
    w = 2.2 * u
    d.rounded_rectangle([5 * u, 10 * u, 25 * u, 22 * u], radius=1.6 * u, outline=WHITE, width=round(w))
    d.rectangle([25.5 * u, 13.5 * u, 27.5 * u, 18.5 * u], fill=WHITE)
    d.rectangle([8 * u, 13 * u, 18 * u, 19 * u], fill=LEAF)
    return im.resize((n, n), Image.LANCZOS)

out = Path(__file__).resolve().parents[2] / "src" / "BatteryMonitor.Tray" / "app.ico"
sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
big = draw(256)
big.save(out, sizes=[(s, s) for s in sizes], append_images=[draw(s) for s in sizes if s != 256])
draw(256).save(Path(__file__).with_name("app-256.png"))
print(out)
