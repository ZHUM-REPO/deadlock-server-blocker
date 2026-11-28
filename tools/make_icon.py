"""Draws src/app.ico: a globe with a red slash (an original, generic design).

Usage: python3 tools/make_icon.py   (needs Pillow)
"""
from pathlib import Path

from PIL import Image, ImageDraw

SCALE = 4                      # draw large, then downsample for smooth edges
SIZE = 256 * SCALE
BACKGROUND = (28, 34, 48, 255)
WHITE = (240, 244, 250, 255)
RED = (229, 72, 77, 255)


def s(value: float) -> int:
    return int(round(value * SCALE))


def draw_icon() -> Image.Image:
    img = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    d.rounded_rectangle((0, 0, SIZE - 1, SIZE - 1), radius=s(52), fill=BACKGROUND)

    # Globe: outline, meridian and equator.
    cx, cy, r = 128, 128, 76
    d.ellipse((s(cx - r), s(cy - r), s(cx + r), s(cy + r)), outline=WHITE, width=s(12))
    d.ellipse((s(cx - 32), s(cy - r), s(cx + 32), s(cy + r)), outline=WHITE, width=s(9))
    d.line((s(cx - r), s(cy), s(cx + r), s(cy)), fill=WHITE, width=s(9))
    d.line((s(cx - 66), s(cy - 38), s(cx + 66), s(cy - 38)), fill=WHITE, width=s(7))
    d.line((s(cx - 66), s(cy + 38), s(cx + 66), s(cy + 38)), fill=WHITE, width=s(7))

    # Red "blocked" slash with a dark border so it reads at 16 px.
    start, end = (s(60), s(196)), (s(196), s(60))
    d.line((start, end), fill=BACKGROUND, width=s(40))
    d.line((start, end), fill=RED, width=s(24))
    for x, y in (start, end):
        d.ellipse((x - s(12), y - s(12), x + s(12), y + s(12)), fill=RED)

    return img.resize((256, 256), Image.LANCZOS)


def main() -> None:
    out = Path(__file__).resolve().parent.parent / "src" / "app.ico"
    icon = draw_icon()
    icon.save(out, format="ICO", sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
    icon.save(out.with_name("app-preview.png"))
    print(f"wrote {out}")


if __name__ == "__main__":
    main()
