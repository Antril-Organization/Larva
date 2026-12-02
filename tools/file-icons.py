"""Draws the icons of Larva's files as SVG (brand/), in the manner of the system's own document icons: a white page
with its corner folded and a fine edge, and on its lower left a tile in the kind's color with the kind's mark drawn in
fine lines. The queen formats take the queen's colors: deep violet and gold.

    python -I tools/file-icons.py brand

- file-lva.svg     Larva libraries (.lva): layers, one on another (a library), on green.
- file-lvo.svg     Larva object files (.lvo): a cube (an object), on teal.
- file-lvm.svg     Larva modules (.lvm): four blocks (a module of parts), on olive.
- file-bind.svg    binding descriptions (.bind): two links of a chain (what binds), on blue.
- file-hive.svg    Hive packages (.hive): three cells of a honeycomb, on amber.
- file-queen.svg   queen files (.queen): the crown, gold on violet, the tile edged in gold.
- file-tqueen.svg  queen profile templates (.tqueen): the crown over the fields of a form, gold on a lighter violet.
- file-qbin.svg    binary queen files (.qbin): the crown over a row of bits, gold on a darker violet.

Each has a -small.svg (16 to 24 pixels, where a page would leave the mark too small to see): the tile alone, its mark
in a stronger line. tools/icons.py turns them into .ico and .icns files.
"""
import os
import sys

HEAD = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">\n'
GOLD = "#D8B46A"


def mark_lva(small=False):
    # Three layers, the top one whole.
    return ('<path d="M50 16 L88 35 L50 54 L12 35 Z"/>'
            '<path d="M12 51 L50 70 L88 51"/>'
            '<path d="M12 67 L50 86 L88 67"/>')


def mark_lvo(small=False):
    # A cube, seen from above a corner.
    return ('<path d="M50 12 L86 31 V69 L50 88 L14 69 V31 Z"/>'
            '<path d="M14 31 L50 50 L86 31 M50 50 V88"/>')


def mark_lvm(small=False):
    # Four blocks, one of them filled (the module's own part).
    return ('<rect x="14" y="14" width="30" height="30" rx="6"/>'
            '<rect x="56" y="14" width="30" height="30" rx="6"/>'
            '<rect x="14" y="56" width="30" height="30" rx="6"/>'
            '<rect x="56" y="56" width="30" height="30" rx="6" class="fill"/>')


def mark_bind(small=False):
    # Two links of a chain, through each other.
    return ('<g transform="rotate(-45 50 50)">'
            '<rect x="6" y="37" width="52" height="26" rx="13"/>'
            '<rect x="42" y="37" width="52" height="26" rx="13"/>'
            '</g>')


def hexagon(cx, cy, r):
    points = [(cx, cy - r), (cx + 0.866 * r, cy - r / 2), (cx + 0.866 * r, cy + r / 2), (cx, cy + r), (cx - 0.866 * r, cy + r / 2), (cx - 0.866 * r, cy - r / 2)]
    return "M" + " L".join(f"{x:.1f} {y:.1f}" for x, y in points) + " Z"


def mark_hive(small=False):
    # Three cells of a honeycomb, the top one filled.
    r = 19
    return (f'<path d="{hexagon(50, 30, r)}" class="fill"/>'
            f'<path d="{hexagon(50 - 0.866 * r - 1.5, 30 + 1.5 * r + 2.5, r)}"/>'
            f'<path d="{hexagon(50 + 0.866 * r + 1.5, 30 + 1.5 * r + 2.5, r)}"/>')


def crown(small=False):
    # The crown of the queen's mark: two points at the sides, a tall triangle between them, the fold that joins the side
    # points under it, and the band (small: a single line).
    band = '<path d="M20 74 H80"/>' if small else '<path d="M20 71 V81 H80 V71"/>'
    return ('<path d="M8 32 L20 71 H80 L92 32"/>'
            '<path d="M8 32 L50 66 L92 32"/>'
            '<path d="M24 71 L50 19 L76 71"/>' + band)


def mark_queen(small=False):
    # The crown in fine gold lines.
    return crown(small)


def mark_tqueen(small=False):
    # The crown over the fields of a form: a template of queen files.
    lines = '' if small else '<path d="M30 94 H44 M56 94 H70" stroke-opacity="0.75"/>'
    return f'<g transform="translate(0 -6)">{crown(small)}</g>' + lines


def mark_qbin(small=False):
    # The crown over a row of bits: a queen file in binary.
    if small:
        return '<g transform="translate(50 40) scale(0.8) translate(-50 -50)">' + crown(True) + '</g><path d="M22 90 H78" stroke-dasharray="10 9"/>'
    return ('<g transform="translate(50 40) scale(0.72) translate(-50 -50)">' + crown() + '</g>'
            '<rect x="16" y="80" width="10" height="12" rx="2" class="fill"/>'
            '<rect x="34" y="80" width="10" height="12" rx="2"/>'
            '<rect x="52" y="80" width="10" height="12" rx="2" class="fill"/>'
            '<rect x="70" y="80" width="10" height="12" rx="2" class="fill"/>')


# name, tile color (top, bottom), mark color, mark, edge of the tile (or None)
KINDS = [
    ("file-lva", ("#1F9D62", "#11663F"), "#FFFFFF", mark_lva, None),
    ("file-lvo", ("#1690A0", "#0B5D69"), "#FFFFFF", mark_lvo, None),
    ("file-lvm", ("#6E8F1E", "#475E10"), "#FFFFFF", mark_lvm, None),
    ("file-bind", ("#2F6FE0", "#1C46A3"), "#FFFFFF", mark_bind, None),
    ("file-hive", ("#E08A1E", "#A85A0B"), "#FFFFFF", mark_hive, None),
    ("file-queen", ("#43297F", "#26164F"), GOLD, mark_queen, GOLD),
    ("file-tqueen", ("#6146A8", "#3C2678"), GOLD, mark_tqueen, GOLD),
    ("file-qbin", ("#2A1B4D", "#120A26"), GOLD, mark_qbin, GOLD),
]


def tile(x, y, size, colors, ink, mark, edge, stroke, small=False):
    """The tile at (x, y), `size` square: its color from top to bottom, an edge, the mark (a 100-unit square) in `ink`."""
    top, bottom = colors
    radius = size * 0.2
    scale = size * 0.62 / 100
    inset = (size - 100 * scale) / 2
    edge_line = (f'<rect x="{x + 3:.1f}" y="{y + 3:.1f}" width="{size - 6:.1f}" height="{size - 6:.1f}" rx="{radius - 3:.1f}" fill="none" stroke="{edge}" stroke-width="{max(3, size / 40):.1f}"/>'
                 if edge else
                 f'<rect x="{x + 1.5:.1f}" y="{y + 1.5:.1f}" width="{size - 3:.1f}" height="{size - 3:.1f}" rx="{radius - 1.5:.1f}" fill="none" stroke="#FFFFFF" stroke-opacity="0.18" stroke-width="3"/>')
    body = (f'  <rect x="{x}" y="{y}" width="{size}" height="{size}" rx="{radius:.1f}" fill="url(#tile)"/>\n'
            f'  {edge_line}\n'
            f'  <g transform="translate({x + inset:.1f} {y + inset:.1f}) scale({scale:.4f})" fill="none" stroke="{ink}" stroke-width="{stroke / scale:.2f}" stroke-linejoin="round" stroke-linecap="round">\n'
            f'    <style>.fill {{ fill: {ink}; }}</style>{mark(small)}\n  </g>\n')
    defs = (f'    <linearGradient id="tile" x1="0" y1="0" x2="0" y2="1">\n'
            f'      <stop offset="0" stop-color="{top}"/>\n      <stop offset="1" stop-color="{bottom}"/>\n    </linearGradient>\n')
    return body, defs


def page(colors, ink, mark, edge):
    """The page with its folded corner and faint lines of text, and the tile over its lower left."""
    body, tile_defs = tile(24, 124, 116, colors, ink, mark, edge, stroke=7.5)
    defs = ('    <filter id="shadow" x="-20%" y="-20%" width="140%" height="140%">\n'
            '      <feDropShadow dx="0" dy="2" stdDeviation="3" flood-color="#000000" flood-opacity="0.22"/>\n'
            '    </filter>\n' + tile_defs)
    lines = "".join(f'<rect x="{x}" y="{y}" width="{w}" height="7" rx="3.5" fill="#D9DDE3"/>'
                    for x, y, w in ((84, 92, 96), (84, 112, 112), (152, 132, 44), (152, 152, 52), (152, 172, 40), (152, 192, 48)))
    return (HEAD + "  <defs>\n" + defs + "  </defs>\n"
            '  <g filter="url(#shadow)">\n'
            '    <path d="M60 14 H164 L216 66 V230 Q216 242 204 242 H60 Q48 242 48 230 V26 Q48 14 60 14 Z" fill="#FFFFFF" stroke="#B9C0C9" stroke-width="3"/>\n'
            '  </g>\n'
            '  <path d="M164 14 V54 Q164 66 176 66 H216 Z" fill="#E8EBEF" stroke="#B9C0C9" stroke-width="3" stroke-linejoin="round"/>\n'
            f'  {lines}\n'
            '  <g filter="url(#shadow)">\n' + body + '  </g>\n'
            "</svg>\n")


def alone(colors, ink, mark, edge):
    """The tile by itself, filling the square: what 16 to 24 pixels show (a stronger line)."""
    body, tile_defs = tile(8, 8, 240, colors, ink, mark, edge, stroke=17, small=True)
    return HEAD + "  <defs>\n" + tile_defs + "  </defs>\n" + body + "</svg>\n"


def icons():
    """{file name: SVG text} of every icon."""
    out = {}
    for name, colors, ink, mark, edge in KINDS:
        out[name + ".svg"] = page(colors, ink, mark, edge)
        out[name + "-small.svg"] = alone(colors, ink, mark, edge)
    return out


if __name__ == "__main__":
    folder = sys.argv[1]
    for name, text in icons().items():
        with open(os.path.join(folder, name), "w", encoding="utf-8", newline="\n") as f:
            f.write(text)
