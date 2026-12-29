"""Generate the BianLu app icon (multi-resolution .ico + marketing PNG)."""
from __future__ import annotations

import sys
from pathlib import Path
from PIL import Image, ImageDraw, ImageFilter


def lerp(a: int, b: int, t: float) -> int:
    return int(round(a + (b - a) * t))


def make_icon(size: int = 1024) -> Image.Image:
    s = size
    grad = Image.new("RGBA", (s, s))
    gp = grad.load()
    start, end = (79, 142, 255), (24, 201, 210)
    for y in range(s):
        for x in range(s):
            t = max(0.0, min(1.0, (x * 0.42 + y * 0.78) / s))
            # soft diagonal gradient with a gentle lift toward the top-left
            lift = max(0.0, 1.0 - ((x / s) ** 2 + (y / s) ** 2) ** 0.5) * 0.10
            r = min(255, lerp(start[0], end[0], t) + int(255 * lift))
            g = min(255, lerp(start[1], end[1], t) + int(255 * lift))
            b = min(255, lerp(start[2], end[2], t) + int(255 * lift))
            gp[x, y] = (r, g, b, 255)

    mask = Image.new("L", (s, s), 0)
    md = ImageDraw.Draw(mask)
    pad = int(s * 0.055)
    md.rounded_rectangle((pad, pad, s - pad, s - pad), radius=int(s * 0.225), fill=255)
    out = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    out.paste(grad, (0, 0), mask)

    # soft top gloss
    gloss = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    gd = ImageDraw.Draw(gloss)
    gd.ellipse((-int(s * 0.24), -int(s * 0.48), int(s * 1.12), int(s * 0.47)), fill=(255, 255, 255, 42))
    gloss = gloss.filter(ImageFilter.GaussianBlur(int(s * 0.018)))
    clipped = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    clipped.paste(gloss, (0, 0), mask)
    out = Image.alpha_composite(out, clipped)

    # crop brackets + central record dot
    mark = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(mark)
    w = int(s * 0.058)
    left, right = int(s * 0.265), int(s * 0.735)
    top, bottom = int(s * 0.305), int(s * 0.695)
    arm = int(s * 0.155)
    white = (255, 255, 255, 248)

    def stroke(points: list[tuple[int, int]]) -> None:
        d.line(points, fill=white, width=w, joint="curve")
        r = w // 2
        for px, py in (points[0], points[-1]):
            d.ellipse((px - r, py - r, px + r, py + r), fill=white)

    stroke([(left + arm, top), (left, top), (left, top + arm)])
    stroke([(right - arm, top), (right, top), (right, top + arm)])
    stroke([(left, bottom - arm), (left, bottom), (left + arm, bottom)])
    stroke([(right, bottom - arm), (right, bottom), (right - arm, bottom)])

    cx, cy = s // 2, s // 2
    r_out, r_in = int(s * 0.135), int(s * 0.078)
    # record dot with a tiny white halo and a faint outer ring
    d.ellipse((cx - r_out, cy - r_out, cx + r_out, cy + r_out), outline=(255, 255, 255, 130), width=max(2, int(s * 0.019)))
    d.ellipse((cx - r_in, cy - r_in, cx + r_in, cy + r_in), fill=(255, 255, 255, 255))
    out = Image.alpha_composite(out, mark)

    # faint inner border for glassy definition
    border = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    bd = ImageDraw.Draw(border)
    bd.rounded_rectangle((pad, pad, s - pad, s - pad), radius=int(s * 0.225), outline=(255, 255, 255, 70), width=max(3, int(s * 0.012)))
    out = Image.alpha_composite(out, border)
    return out


def main() -> int:
    root = Path(__file__).resolve().parents[1]
    assets = root / "src" / "BianLu" / "Assets"
    docs = root / "docs"
    assets.mkdir(parents=True, exist_ok=True)
    docs.mkdir(parents=True, exist_ok=True)
    master = make_icon(1024)
    master.save(docs / "logo.png")
    sizes = [256, 128, 64, 48, 32, 24, 16]
    frames = [master.resize((n, n), Image.Resampling.LANCZOS) for n in sizes]
    frames[0].save(assets / "app.ico", format="ICO", sizes=[(n, n) for n in sizes], append_images=frames[1:])
    print("wrote", assets / "app.ico")
    print("wrote", docs / "logo.png")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
