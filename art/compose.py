#!/usr/bin/env python3
"""Rebuild SpiderHook Nexus, GitHub, and launcher icon PNGs from text-free source paintings.

Run: python3 art/compose.py
Typography is applied separately so source paintings stay text-free.
Matches the Frostdev mod art pipeline (Busy Hands / More Flame Altars).
"""
from __future__ import annotations

import json
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter, ImageFont, ImageOps, PngImagePlugin

ROOT = Path(__file__).resolve().parent
REPO = ROOT.parent
SOURCE = ROOT / "source"
ORIGINALS = SOURCE / "originals"

TITLE = "SpiderHook"
THUMB_LINE = "Grapple to any wall, cliff or roof  ·  a Kiln mod"
BANNER_LINE = "Grapple anywhere · for Enshrouded"
SOCIAL_LINE = "Grapple to any surface in Enshrouded · Kiln mod (MIT)"

BOLD = "/usr/share/fonts/noto/NotoSerifDisplay-Bold.ttf"
REGULAR = "/usr/share/fonts/noto/NotoSerif-Regular.ttf"
CREAM = (255, 242, 215, 255)
SECONDARY = (236, 226, 208, 255)

SIZES = {
    "thumb_1920x1080.png": (1920, 1080),
    "nexus_main_1280x720.png": (1280, 720),
    "banner_1300x372.png": (1300, 372),
    "nexus_banner_1920x480.png": (1920, 480),
    "github_social_1280x640.png": (1280, 640),
    "contact_sheet.png": (1380, 1340),
}


def cover(src_path: Path, size: tuple[int, int], center=(0.5, 0.5)) -> Image.Image:
    with Image.open(src_path) as painting:
        return ImageOps.fit(
            painting.convert("RGBA"),
            size,
            Image.Resampling.LANCZOS,
            centering=center,
        )


def scrim(image: Image.Image, stops: list[tuple[float, int]], vertical: bool = False) -> Image.Image:
    """Subtle smooth darkening behind typography without flat boxes."""
    length = image.height if vertical else image.width
    ramp = []
    for index in range(length):
        fraction = index / max(1, length - 1)
        for (start, a), (end, b) in zip(stops, stops[1:]):
            if start <= fraction <= end:
                span = end - start
                t = (fraction - start) / span if span > 0 else 0.0
                ramp.append(round(a + (b - a) * t))
                break
        else:
            raise ValueError("Scrim stops must cover 0 through 1")
    strip = Image.new("L", (1, length) if vertical else (length, 1))
    strip.putdata(ramp)
    layer = Image.new("RGBA", image.size, (5, 20, 26, 0))
    layer.putalpha(strip.resize(image.size))
    return Image.alpha_composite(image, layer)


def fitted_font(text: str, path: str, maximum: int, width: int) -> ImageFont.FreeTypeFont:
    for size in range(maximum, 11, -1):
        font = ImageFont.truetype(path, size)
        if all(font.getbbox(line)[2] - font.getbbox(line)[0] <= width for line in text.split("\n")):
            return font
    raise ValueError(f"Text does not fit: {text!r}")


def lettering(
    image: Image.Image,
    text: str,
    xy: tuple[int, int],
    font: ImageFont.FreeTypeFont,
    color=CREAM,
    spacing: int = 0,
    shadow: int = 3,
):
    """Draw text at visible top-left with a soft shadow and checked bounds."""
    mask = Image.new("L", image.size)
    draw = ImageDraw.Draw(mask)
    x, y = xy
    for index, line in enumerate(text.split("\n")):
        left, top, right, bottom = font.getbbox(line)
        line_y = y + index * (font.size + spacing)
        bounds = (x, line_y, x + right - left, line_y + bottom - top)
        assert 0 <= bounds[0] < bounds[2] <= image.width, (text, bounds)
        assert 0 <= bounds[1] < bounds[3] <= image.height, (text, bounds)
        draw.text((x - left, line_y - top), line, font=font, fill=255)
    shadow_mask = Image.new("L", image.size)
    shadow_mask.paste(mask, (0, shadow))
    shadow_mask = shadow_mask.filter(ImageFilter.GaussianBlur(max(1.0, image.width / 380)))
    shade = Image.new("RGBA", image.size, (0, 5, 10, 0))
    shade.putalpha(shadow_mask.point(lambda value: round(value * 0.85)))
    image.alpha_composite(shade)
    ink = Image.new("RGBA", image.size, color)
    ink.putalpha(mask)
    image.alpha_composite(ink)
    return mask.getbbox()


def save_rgb(image: Image.Image, name: str, artwork: str, copy: list[str], boxes: list):
    assert image.size == SIZES[name], (name, image.size)
    metadata = PngImagePlugin.PngInfo()
    metadata.add_text("Title", TITLE)
    metadata.add_text("Artwork", artwork)
    metadata.add_text("Visible copy", json.dumps(copy, ensure_ascii=False))
    metadata.add_text("Text bounds", json.dumps(boxes))
    image.convert("RGB").save(ROOT / name, pnginfo=metadata, optimize=True)


def make_thumbnail():
    name = "thumb_1920x1080.png"
    image = cover(ORIGINALS / "spiderhook_landscape.jpg", SIZES[name], center=(0.5, 0.5))
    image = scrim(image, [(0, 105), (0.28, 70), (0.46, 0), (1, 0)])
    image = scrim(image, [(0, 0), (0.76, 0), (1, 155)], vertical=True)
    title = fitted_font("Spider\nHook", BOLD, 176, 560)
    boxes = [lettering(image, "Spider\nHook", (104, 240), title, spacing=4, shadow=5)]
    line = fitted_font(THUMB_LINE, REGULAR, 38, 1696)
    boxes.append(lettering(image, THUMB_LINE, (108, 968), line, SECONDARY, shadow=3))
    save_rgb(image, name, "spiderhook_landscape.jpg", [TITLE, THUMB_LINE], boxes)

    # 1280x720 standard Nexus main image
    main_img = image.resize(SIZES["nexus_main_1280x720.png"], Image.Resampling.LANCZOS)
    save_rgb(main_img, "nexus_main_1280x720.png", "thumb_1920x1080.png", [TITLE, THUMB_LINE], [])


def make_banners():
    # Standard Nexus banner (1300x372)
    name = "banner_1300x372.png"
    image = cover(ORIGINALS / "spiderhook_banner.jpg", SIZES[name], center=(0.5, 0.54))
    image = scrim(image, [(0, 110), (0.28, 65), (0.46, 0), (1, 0)])
    image = scrim(image, [(0, 0), (0.76, 0), (1, 115)], vertical=True)
    title = fitted_font(TITLE, BOLD, 78, 460)
    boxes = [lettering(image, TITLE, (48, 122), title, shadow=3)]
    line = fitted_font(BANNER_LINE, REGULAR, 24, 640)
    boxes.append(lettering(image, BANNER_LINE, (50, 322), line, SECONDARY, shadow=2))
    save_rgb(image, name, "spiderhook_banner.jpg", [TITLE, BANNER_LINE], boxes)

    # Wide Nexus header banner (1920x480)
    wname = "nexus_banner_1920x480.png"
    wide = cover(ORIGINALS / "spiderhook_banner.jpg", SIZES[wname], center=(0.5, 0.54))
    wide = scrim(wide, [(0, 110), (0.28, 65), (0.46, 0), (1, 0)])
    wide = scrim(wide, [(0, 0), (0.76, 0), (1, 115)], vertical=True)
    wtitle = fitted_font(TITLE, BOLD, 108, 660)
    wboxes = [lettering(wide, TITLE, (72, 156), wtitle, shadow=4)]
    wline = fitted_font(BANNER_LINE, REGULAR, 32, 920)
    wboxes.append(lettering(wide, BANNER_LINE, (76, 412), wline, SECONDARY, shadow=3))
    save_rgb(wide, wname, "spiderhook_banner.jpg", [TITLE, BANNER_LINE], wboxes)


def make_github_social():
    name = "github_social_1280x640.png"
    image = cover(ORIGINALS / "spiderhook_banner.jpg", SIZES[name], center=(0.5, 0.5))
    image = scrim(image, [(0, 115), (0.34, 70), (0.54, 0), (1, 0)])
    image = scrim(image, [(0, 0), (0.76, 0), (1, 145)], vertical=True)
    title = fitted_font("Spider\nHook", BOLD, 124, 460)
    boxes = [lettering(image, "Spider\nHook", (68, 134), title, spacing=4, shadow=4)]
    line = fitted_font(SOCIAL_LINE, REGULAR, 28, 1140)
    boxes.append(lettering(image, SOCIAL_LINE, (70, 566), line, SECONDARY, shadow=3))
    save_rgb(image, name, "spiderhook_banner.jpg", [TITLE, SOCIAL_LINE], boxes)


def make_icon():
    """Produce circular-masked 256x256 RGBA mod-icon.png and art/icon_256.png."""
    with Image.open(ORIGINALS / "spiderhook_icon.jpg") as src:
        sq = ImageOps.fit(src.convert("RGBA"), (512, 512), Image.Resampling.LANCZOS, centering=(0.5, 0.5))
    # Circular alpha mask hugging the outer stone medallion ring (radius ~45% of canvas)
    mask = Image.new("L", (512, 512), 0)
    draw = ImageDraw.Draw(mask)
    pad = 36
    draw.ellipse((pad, pad, 512 - pad, 512 - pad), fill=255)
    mask = mask.filter(ImageFilter.GaussianBlur(1.5))
    sq.putalpha(mask)
    icon_256 = sq.resize((256, 256), Image.Resampling.LANCZOS)
    icon_256.save(ROOT / "icon_256.png", optimize=True)
    icon_256.save(REPO / "mod-icon.png", optimize=True)
    print(f"mod-icon.png: 256x256 RGBA | {(REPO / 'mod-icon.png').stat().st_size:,} bytes")


def make_contact_sheet():
    image = Image.new("RGBA", SIZES["contact_sheet.png"], (9, 25, 32, 255))
    label = ImageFont.truetype(REGULAR, 22)
    heading = ImageFont.truetype(BOLD, 30)
    boxes = [lettering(image, "SpiderHook · Nexus & GitHub art", (40, 28), heading)]
    with Image.open(ROOT / "thumb_1920x1080.png") as thumb:
        image.alpha_composite(
            thumb.convert("RGBA").resize((1040, 585), Image.Resampling.LANCZOS),
            (40, 86),
        )
    with Image.open(ROOT / "icon_256.png") as icon:
        image.alpha_composite(icon.convert("RGBA"), (1104, 240))
    boxes.append(lettering(image, "Thumbnail · 1920 × 1080", (40, 686), label, SECONDARY))
    boxes.append(lettering(image, "Icon · 256 × 256", (1104, 512), label, SECONDARY))
    with Image.open(ROOT / "banner_1300x372.png") as banner:
        image.alpha_composite(banner.convert("RGBA"), (40, 748))
    boxes.append(lettering(image, "Nexus Banner · 1300 × 372 (also 1920 × 480 & GitHub 1280 × 640)", (40, 1136), label, SECONDARY))
    save_rgb(image, "contact_sheet.png", "SpiderHook final art set", [TITLE], boxes)


def verify():
    for name, size in SIZES.items():
        with Image.open(ROOT / name) as image:
            image.load()
            assert image.size == size, (name, image.size, size)
            assert image.mode == "RGB", (name, image.mode)
        print(f"{name}: {size[0]}x{size[1]} | {(ROOT / name).stat().st_size:,} bytes")


def main():
    make_thumbnail()
    make_banners()
    make_github_social()
    make_icon()
    make_contact_sheet()
    verify()


if __name__ == "__main__":
    main()
