"""Compose docs/preview.png from the real window captures and generated app icon."""
from __future__ import annotations

from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter, ImageFont


ROOT = Path(__file__).resolve().parents[1]
DOCS = ROOT / "docs"
W, H = 1200, 630


def font(name: str, size: int) -> ImageFont.FreeTypeFont:
    return ImageFont.truetype(str(Path("C:/Windows/Fonts") / name), size)


def rounded(draw: ImageDraw.ImageDraw, box, radius, fill=None, outline=None, width=1):
    draw.rounded_rectangle(box, radius=radius, fill=fill, outline=outline, width=width)


def main() -> int:
    # Background: deep navy gradient.
    bg = Image.new("RGB", (W, H))
    px = bg.load()
    for y in range(H):
        for x in range(W):
            t = (x / W) * 0.55 + (y / H) * 0.45
            r = int(7 + 9 * t)
            g = int(15 + 17 * t)
            b = int(29 + 29 * t)
            px[x, y] = (r, g, b)
    canvas = bg.convert("RGBA")

    # Soft coloured glows.
    glow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    gd.ellipse((730, -70, 1280, 450), fill=(45, 121, 255, 120))
    gd.ellipse((-170, 330, 480, 850), fill=(23, 202, 200, 90))
    glow = glow.filter(ImageFilter.GaussianBlur(110))
    canvas = Image.alpha_composite(canvas, glow)
    d = ImageDraw.Draw(canvas)

    # Left: brand + copy.
    logo = Image.open(DOCS / "logo.png").convert("RGBA").resize((94, 94), Image.Resampling.LANCZOS)
    canvas.alpha_composite(logo, (64, 62))
    d.text((176, 60), "边录", font=font("msyhbd.ttc", 66), fill=(247, 250, 255, 255))
    d.text((180, 146), "B I A N L U   ·   悬浮录屏与截图   ·   by拾遗", font=font("msyh.ttc", 16), fill=(117, 169, 255, 255))

    d.text((64, 204), "贴边悬浮的录屏与截图小工具", font=font("msyhbd.ttc", 30), fill=(240, 245, 255, 255))
    d.text((65, 254), "轻巧挂边，随手截屏、录屏，不打断当前工作。", font=font("msyh.ttc", 18), fill=(161, 183, 214, 255))

    items = [
        ("悬浮球自动贴边收起，可左右拖动吸附"),
        ("区域 / 全屏截屏，保存 PNG 并复制到剪贴板"),
        ("720P / 1080P / 4K · 30–120 FPS，帧率无上限"),
        ("录制系统声 / 麦克风，H.264 + AAC 高清 MP4"),
        ("悬浮球 70–150% 大小、透明度 0–60%、深浅主题可调"),
    ]
    y = 312
    for line in items:
        d.rounded_rectangle((66, y + 8, 76, y + 18), radius=5, fill=(75, 180, 255, 255))
        d.ellipse((69, y + 11, 73, y + 15), fill=(255, 255, 255, 255))
        d.text((92, y), line, font=font("msyh.ttc", 20), fill=(213, 225, 242, 255))
        y += 39

    # Footer chips.
    chips = ["Windows 10 / 11", "x64", "便携版", "含音频", "v1.1.7", "by拾遗"]
    cx = 64
    for chip in chips:
        f = font("msyh.ttc", 15)
        tw = d.textlength(chip, font=f)
        cw = int(tw + 28)
        rounded(d, (cx, 548, cx + cw, 586), 19, fill=(18, 35, 56, 235), outline=(57, 87, 125, 255), width=1)
        d.text((cx + 14, 556), chip, font=f, fill=(183, 206, 236, 255))
        cx += cw + 10

    # Right: frosted showcase card with real window captures.
    card = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    cd = ImageDraw.Draw(card)
    rounded(cd, (650, 48, 1136, 584), 34, fill=(14, 28, 49, 236), outline=(70, 105, 152, 220), width=1)
    # Subtle top highlight line.
    cd.line((692, 49, 1094, 49), fill=(114, 153, 211, 100), width=1)
    canvas = Image.alpha_composite(canvas, card)
    d = ImageDraw.Draw(canvas)
    d.text((680, 74), "悬浮球", font=font("msyhbd.ttc", 18), fill=(158, 187, 225, 255))
    d.text((1088, 78), "可调透明度", font=font("msyh.ttc", 14), fill=(111, 143, 187, 255), anchor="ra")

    # Default opacity screenshot (scaled down to fit).
    dock = Image.open(DOCS / "dock-expanded.png").convert("RGBA")
    dw, dh = dock.size
    scale = 1.16
    dock_small = dock.resize((int(dw * scale), int(dh * scale)), Image.Resampling.LANCZOS)
    canvas.alpha_composite(dock_small, (678, 142))

    # High transparency preview.
    d.text((948, 146), "45% 透明", font=font("msyh.ttc", 14), fill=(111, 143, 187, 255))
    trans = Image.open(DOCS / "dock-translucent.png").convert("RGBA")
    trans_small = trans.resize((181, int(trans.height * 181 / trans.width)), Image.Resampling.LANCZOS)
    canvas.alpha_composite(trans_small, (940, 178))

    d.text((684, 512), "拖动吸附屏幕边缘 · 悬停展开 · 单击执行", font=font("msyh.ttc", 15), fill=(151, 177, 212, 255))
    d.text((684, 540), "录制时自动隐藏，不进入视频画面", font=font("msyh.ttc", 15), fill=(102, 200, 207, 255))

    out = canvas.convert("RGB")
    out.save(DOCS / "preview.png", optimize=True)
    print("wrote", DOCS / "preview.png")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
