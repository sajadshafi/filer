#!/usr/bin/env python3
"""Renders brand/*.svg to every PNG and ICO the apps and store pages use. Needs Chrome and Pillow.

usage: render-brand.py <path to chrome>
"""
import json
import pathlib
import subprocess
import sys
import tempfile

from PIL import Image

ROOT = pathlib.Path(__file__).resolve().parent.parent
BRAND, IOS = ROOT / "brand", ROOT / "src/ios/Filer/Assets.xcassets"
GREEN, CREAM, YELLOW, INK = "#0B6B57", "#FFF7E8", "#FFC845", "#10231E"
MARK = """<g fill="none" stroke-width="104" stroke-linecap="round" stroke-linejoin="round">
<path stroke="{f}" d="M322 806V298H706M616 206L712 298L616 390"/>
<path stroke="{a}" d="M732 652H512M600 560L506 652L600 744"/></g>"""
FONT = "font-family=\"'Segoe UI Variable Display','Segoe UI',sans-serif\""


def svg(width, height, body):
    return f'<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{height}" viewBox="0 0 {width} {height}">{body}</svg>\n'


def mark(x, y, size, f=CREAM, a=YELLOW, tile=None):
    back = f'<rect width="1024" height="1024" rx="230" fill="{tile}"/>' if tile else ""
    return f'<g transform="translate({x} {y}) scale({size / 1024})">{back}{MARK.format(f=f, a=a)}</g>'


def phone(x, y, h):
    w = h * 0.49
    return f"""<g transform="translate({x} {y})"><rect width="{w}" height="{h}" rx="{h * .085}" fill="{INK}"/>
<rect x="{h * .025}" y="{h * .025}" width="{w - h * .05}" height="{h * .95}" rx="{h * .062}" fill="{CREAM}"/>
<rect x="{w / 2 - h * .055}" y="{h * .05}" width="{h * .11}" height="{h * .026}" rx="{h * .013}" fill="{INK}"/></g>"""


def laptop(x, y, w):
    h = w * 0.62
    return f"""<g transform="translate({x} {y})"><rect x="{w * .08}" width="{w * .84}" height="{h * .88}" rx="{w * .03}" fill="{INK}"/>
<rect x="{w * .105}" y="{w * .025}" width="{w * .79}" height="{h * .88 - w * .05}" rx="{w * .012}" fill="{CREAM}"/>
<path d="M0 {h * .88}H{w}V{h * .92}Q{w} {h} {w * .95} {h}H{w * .05}Q0 {h} 0 {h * .92}Z" fill="{INK}"/></g>"""


def arrow(x1, x2, y, color, width):
    d = -1 if x2 < x1 else 1
    s = width * 1.9
    return (f'<path d="M{x1} {y}H{x2}M{x2 - d * s} {y - s}L{x2} {y}L{x2 - d * s} {y + s}" fill="none" stroke="{color}" '
            f'stroke-width="{width}" stroke-linecap="round" stroke-linejoin="round"/>')


def scene(x, y, s):
    """Phone and laptop with one arrow each way. About 560 x 400 at s = 1."""
    return (f'<g transform="translate({x} {y}) scale({s})">' + phone(0, 30, 340) + laptop(262, 78, 400)
            + arrow(120, 344, 160, GREEN, 24) + arrow(344, 120, 250, "#E0A100", 24) + "</g>")


def text(x, y, size, value, color, weight=700, spacing=0):
    return f'<text x="{x}" y="{y}" {FONT} font-size="{size}" font-weight="{weight}" letter-spacing="{spacing}" fill="{color}">{value}</text>'


def banner(width, height, k, art):
    left = 80 * k
    body = [f'<rect width="{width}" height="{height}" fill="{GREEN}"/>',
            f'<circle cx="{width - 330 * k}" cy="{height / 2}" r="{330 * k}" fill="{YELLOW}"/>',
            mark(left - 14 * k, height / 2 - 232 * k, 120 * k, tile="#0E8169"),
            text(left + 126 * k, height / 2 - 146 * k, 66 * k, "Filer", CREAM, 700, -1 * k),
            text(left, height / 2 + 2 * k, 62 * k, "iPhone to PC.", CREAM, 700, -1.2 * k),
            text(left, height / 2 + 78 * k, 62 * k, "PC to iPhone.", YELLOW, 700, -1.2 * k),
            text(left, height / 2 + 146 * k, 28 * k, "Direct. No cloud, no account, no ads.", CREAM, 400)]
    return svg(width, height, "".join(body) + scene(*art))


FILES = {
    "icon": svg(1024, 1024, f'<rect width="1024" height="1024" fill="{GREEN}"/>' + mark(0, 0, 1024)),
    "logo": svg(1024, 1024, mark(0, 0, 1024, tile=GREEN)),
    "mark-dark-on-light": svg(1024, 1024, mark(0, 0, 1024, f=GREEN, a="#E0A100")),
    "wordmark-light-background": svg(1500, 512, mark(40, 56, 400, tile=GREEN) + text(500, 344, 270, "Filer", INK, 700, -6)),
    "wordmark-dark-background": svg(1500, 512, mark(40, 56, 400, tile=GREEN) + text(500, 344, 270, "Filer", CREAM, 700, -6)),
    "banner-social-1280x640": banner(1280, 640, 1, (610, 120, 0.98)),
    "banner-wide-1500x500": banner(1500, 500, 0.95, (850, 58, 0.95)),
    "banner-store-1920x1080": banner(1920, 1080, 1.5, (915, 240, 1.47)),
}


def render(chrome, name, scale=1.0, opaque=False):
    source = BRAND / f"{name}.svg"
    head = source.read_text(encoding="utf-8").split('"')
    width, height = int(head[3]), int(head[5])
    with tempfile.TemporaryDirectory() as folder:
        page, shot = pathlib.Path(folder, "p.html"), pathlib.Path(folder, "p.png")
        page.write_text("<meta charset=utf-8><style>*{margin:0}svg{display:block}</style>" + source.read_text(encoding="utf-8"), "utf-8")
        subprocess.run([chrome, "--headless=new", "--disable-gpu", "--hide-scrollbars", f"--force-device-scale-factor={scale}",
                        "--default-background-color=00000000", f"--window-size={width},{height}", f"--user-data-dir={folder}/profile",
                        f"--screenshot={shot}", page.as_uri()], check=True, capture_output=True, timeout=60)
        image = Image.open(shot).convert("RGB" if opaque else "RGBA")
        image.load()
    return image.crop((0, 0, int(width * scale), int(height * scale)))


def main(chrome):
    (BRAND / "png").mkdir(parents=True, exist_ok=True)
    for name, content in FILES.items():
        (BRAND / f"{name}.svg").write_text(content, "utf-8", newline="\n")
    images = {name: render(chrome, name, opaque=name == "icon" or name.startswith("banner")) for name in FILES}
    for name, image in images.items():
        image.save(BRAND / "png" / f"{name}.png", optimize=True)
    logo = images["logo"]
    windows = ROOT / "src/desktop/Filer.Windows/Assets"
    logo.save(windows / "Filer.ico", sizes=[(n, n) for n in (16, 20, 24, 32, 40, 48, 64, 128, 256)])
    logo.resize((96, 96), Image.LANCZOS).save(windows / "Logo.png", optimize=True)
    info = {"author": "xcode", "version": 1}
    images["icon"].save(IOS / "AppIcon.appiconset/icon.png", optimize=True)  # Apple rejects icons with transparency.
    logo.resize((96, 96), Image.LANCZOS).save(IOS / "Logo.imageset/logo.png", optimize=True)

    def rgb(value):
        return {"color-space": "srgb", "components": dict(alpha="1.000", **{c: f"0x{value[i:i + 2]}" for c, i in (("red", 1), ("green", 3), ("blue", 5))})}

    contents = {
        "": {"info": info},
        "AppIcon.appiconset": {"images": [{"filename": "icon.png", "idiom": "universal", "platform": "ios", "size": "1024x1024"}], "info": info},
        "Logo.imageset": {"images": [{"filename": "logo.png", "idiom": "universal", "scale": "3x"}], "info": info},
        "AccentColor.colorset": {"colors": [
            {"color": rgb(GREEN), "idiom": "universal"},
            {"appearances": [{"appearance": "luminosity", "value": "dark"}], "color": rgb("#2FAE92"), "idiom": "universal"}], "info": info},
    }
    for folder, value in contents.items():
        (IOS / folder / "Contents.json").write_text(json.dumps(value, indent=2) + "\n", "utf-8", newline="\n")


if __name__ == "__main__":
    main(sys.argv[1])
