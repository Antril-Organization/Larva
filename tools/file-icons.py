"""Draws the icons of Larva's files as SVG (brand/): the kind's mark alone, in the kind's color, with no tile behind it.
On a white page with its corner folded (what Explorer and Finder show), and by itself (-small.svg: what 16 to 24 pixels
and the editor's file list show, on light and dark themes alike).

    python -I tools/file-icons.py brand

- file-lva.svg     Larva libraries (.lva): layers, one on another (a library), green.
- file-lvo.svg     Larva object files (.lvo): a cube (an object), teal.
- file-lvm.svg     Larva modules (.lvm): four blocks (a module of parts), olive.
- file-bind.svg    binding descriptions (.bind): two links of a chain (what binds), blue.
- file-hive.svg    Hive packages (.hive): three cells of a honeycomb, amber.
- file-weave.svg   Weave pages and components (.weave): the brackets of a tag around a slash, rose.
- file-queen.svg   queen files (.queen): the crown, gold.
- file-tqueen.svg  queen profile templates (.tqueen): the crown over the fields of a form, violet.
- file-qbin.svg    binary queen files (.qbin): the crown over a row of bits, a greyer violet.

tools/icons.py turns them into .ico and .icns files. A language draws its own files' icon with page() and alone() (Antril:
its tools/file-icon.py).
"""
import os
import sys

HEAD = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">\n'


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


def mark_weave(small=False):
    # A tag's brackets around a slash: markup (with code in it).
    return ('<path d="M32 26 L8 50 L32 74"/>'
            '<path d="M68 26 L92 50 L68 74"/>'
            '<path d="M58 18 L42 82"/>')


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
    # The crown.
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


# name, color, mark
KINDS = [
    ("file-lva", "#1F9D62", mark_lva),
    ("file-lvo", "#1690A0", mark_lvo),
    ("file-lvm", "#7A9B22", mark_lvm),
    ("file-bind", "#2F6FE0", mark_bind),
    ("file-hive", "#E08A1E", mark_hive),
    ("file-weave", "#D6336C", mark_weave),
    ("file-queen", "#D4A443", mark_queen),
    ("file-tqueen", "#8063D0", mark_tqueen),
    ("file-qbin", "#7C6DAE", mark_qbin),
]


def symbol(x, y, size, color, mark, stroke, small=False):
    """The mark (a 100-unit square) drawn in `color` in the square at (x, y), `size` wide, its lines `stroke` thick."""
    scale = size / 100
    return (f'  <g transform="translate({x:.1f} {y:.1f}) scale({scale:.4f})" fill="none" stroke="{color}" stroke-width="{stroke / scale:.2f}" stroke-linejoin="round" stroke-linecap="round">\n'
            f'    <style>.fill {{ fill: {color}; }}</style>{mark(small)}\n  </g>\n')


def page(color, mark):
    """The page with its folded corner and faint lines of text, and the mark on its lower part."""
    lines = "".join(f'<rect x="{x}" y="{y}" width="{w}" height="7" rx="3.5" fill="#D9DDE3"/>'
                    for x, y, w in ((72, 44, 80), (72, 62, 112), (72, 80, 96)))
    return (HEAD + "  <defs>\n"
            '    <filter id="shadow" x="-20%" y="-20%" width="140%" height="140%">\n'
            '      <feDropShadow dx="0" dy="2" stdDeviation="3" flood-color="#000000" flood-opacity="0.22"/>\n'
            '    </filter>\n'
            "  </defs>\n"
            '  <g filter="url(#shadow)">\n'
            '    <path d="M60 14 H164 L216 66 V230 Q216 242 204 242 H60 Q48 242 48 230 V26 Q48 14 60 14 Z" fill="#FFFFFF" stroke="#B9C0C9" stroke-width="3"/>\n'
            '  </g>\n'
            '  <path d="M164 14 V54 Q164 66 176 66 H216 Z" fill="#E8EBEF" stroke="#B9C0C9" stroke-width="3" stroke-linejoin="round"/>\n'
            f'  {lines}\n'
            + symbol(77, 110, 110, color, mark, stroke=9) +
            "</svg>\n")


def alone(color, mark):
    """The mark by itself, filling the square: what 16 to 24 pixels show (a stronger line)."""
    return HEAD + symbol(12, 12, 232, color, mark, stroke=21, small=True) + "</svg>\n"


def icons():
    """{file name: SVG text} of every icon."""
    out = {}
    for name, color, mark in KINDS:
        out[name + ".svg"] = page(color, mark)
        out[name + "-small.svg"] = alone(color, mark)
    return out


if __name__ == "__main__":
    folder = sys.argv[1]
    for name, text in icons().items():
        with open(os.path.join(folder, name), "w", encoding="utf-8", newline="\n") as f:
            f.write(text)
