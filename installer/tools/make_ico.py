#!/usr/bin/env python3
"""Renders assets/remotebridge.svg into assets/remotebridge.ico (16/24/32/48/64/256).

Needs Pillow and cairosvg:  pip install pillow cairosvg
Usage: python installer/tools/make_ico.py [svg] [ico]
"""
import io
import sys
from pathlib import Path

import cairosvg
from PIL import Image

SIZES = [16, 24, 32, 48, 64, 256]
root = Path(__file__).resolve().parents[2]
svg = Path(sys.argv[1]) if len(sys.argv) > 1 else root / "assets" / "remotebridge.svg"
ico = Path(sys.argv[2]) if len(sys.argv) > 2 else root / "assets" / "remotebridge.ico"

# Render each frame from the vector at its own size, so small frames stay crisp.
frames = [
    Image.open(io.BytesIO(cairosvg.svg2png(url=str(svg), output_width=s, output_height=s))).convert("RGBA")
    for s in SIZES
]
frames[-1].save(ico, format="ICO", sizes=[(s, s) for s in SIZES], append_images=frames[:-1])
print(f"wrote {ico} ({', '.join(map(str, SIZES))})")
