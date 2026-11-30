# RemoteBridge Suite visual identity

One suite mark and two product marks, all drawn from the same bridge.

## Files

| File | What it is |
|---|---|
| `remotebridge.svg` | Suite mark, 512x512, on a rounded tile that carries its own background. White towers and cable, teal deck, two faint bars below as the span's reflection. |
| `scanbridge.svg` | ScanBridge mark: the suite bridge with a scan beam beneath the deck, a teal bar between two white capture ticks. |
| `printbridge.svg` | PrintBridge mark: the suite bridge with a white page beneath the deck, carrying two teal lines. |
| `scanbridge-mono.svg` | The ScanBridge mark with no tile, every part drawn in `currentColor`, so it takes the colour of the text it sits in. For a README header, a print, a XAML `Fill` binding: anywhere the host supplies its own background. Not for the tray; see below. |
| `remotebridge.ico`, `scanbridge.ico`, `printbridge.ico` | Windows icons, six frames each (16, 24, 32, 48, 64, 256 px), 32-bit with real alpha. This is what an `.exe`, a shortcut or a tray icon loads; SVG is not a native Windows icon format. Generated from the SVGs, never edited by hand. |

The projects' `ApplicationIcon` entries point at `scanbridge.ico`; the file name is stable and
only the artwork behind it changes.

## The mark

A suspension bridge: two towers, a cable that dips between them and rises to the abutments,
and a deck. The silhouette has to survive being small, and a deck, two towers and a dipping
cable read as *bridge* in one glance where a plain crossbar reads as a minus sign. It is
drawn with heavy strokes and no fine detail, so the same drawing holds at 16 px.

Each product adds one thing beneath the deck, the thing it carries across: a scan beam for
ScanBridge, a page for PrintBridge. The suite mark carries nothing; it shows only the span's
reflection.

## Colour

| Name | Hex | Used for |
|---|---|---|
| Bridge Navy | `#214A8C` | The tile, in every SVG and every ICO frame. |
| Paper White | `#FFFFFF` | Towers, cable, capture ticks, the page, and the reflection bars (at 35% and 20% opacity). |
| Span Teal | `#2EC4B6` | The deck, the scan beam and the page lines. The one accent; each mark is two colours. |

**Why a tile and not a bare glyph.** A tray icon has no say in what it is drawn against: a
light taskbar, a dark one, or an accent colour the user picked. A bare glyph would have to
survive all three with one baked-in colour. A tile brings its own background, so the only
contrast that matters is ink against tile, and that one is fixed.

`scanbridge-mono.svg` gives that up deliberately: it inherits `currentColor` and so can
guarantee nothing about its background. Correct for a document, which sets both. Wrong for
a tray, which sets neither.

## Geometry

Everything is drawn in a 512-unit square.

- Tile: `512x512`, corner radius `92`.
- Towers: `M152 130V268` and `M360 130V268`, stroke `22`, round caps.
- Cable: one path from `(60,268)` up over the left tower at `(152,130)`, dipping to
  `(256,236)`, over the right tower at `(360,130)` and down to `(452,268)`, stroke `22`.
- Deck: a rounded bar at `(56,268)`, `400x30`, radius `15`.
- Suite reflection: bars at `(136,340,240x22)` and `(196,384,120x22)`, radius `11`.
- Scan beam (ScanBridge): a bar at `(136,376,240x22)` between two ticks at `(96,352,22x70)`
  and `(394,352,22x70)`.
- Page (PrintBridge): a sheet at `(186,336,140x100)`, radius `14`, with line bars at
  `(210,364,92x16)` and `(210,394,60x16)`.

## Regenerating the icons

`installer/tools/make_ico.py` renders each SVG at every frame size directly from the vector
(so small frames stay crisp) and writes the `.ico` files next to them.

```
pip install pillow cairosvg
python installer/tools/make_ico.py
```

With no arguments it writes all three icons. With two arguments (`svg ico`) it renders one.
