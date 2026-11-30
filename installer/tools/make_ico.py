#!/usr/bin/env python3
"""Renders the mark SVGs in assets/ into Windows icons (16/24/32/48/64/256).

With no arguments writes remotebridge.ico, scanbridge.ico and printbridge.ico next to the
SVGs. With arguments renders one file.

Needs Pillow and cairosvg:  pip install pillow cairosvg
Usage: python installer/tools/make_ico.py [svg ico]
"""
import io
import sys
from pathlib import Path

import cairosvg
from PIL import Image

SIZES = [16, 24, 32, 48, 64, 256]
root = Path(__file__).resolve().parents[2]


def render(svg: Path, ico: Path) -> None:
    # Render each frame from the vector at its own size, so small frames stay crisp.
    frames = [
        Image.open(io.BytesIO(cairosvg.svg2png(url=str(svg), output_width=s, output_height=s))).convert("RGBA")
        for s in SIZES
    ]
    frames[-1].save(ico, format="ICO", sizes=[(s, s) for s in SIZES], append_images=frames[:-1])
    print(f"wrote {ico} ({', '.join(map(str, SIZES))})")


if len(sys.argv) == 3:
    render(Path(sys.argv[1]), Path(sys.argv[2]))
else:
    for name in ("remotebridge", "scanbridge", "printbridge"):
        render(root / "assets" / f"{name}.svg", root / "assets" / f"{name}.ico")
