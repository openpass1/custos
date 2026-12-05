"""Generate CUSTOS Monitor's web icons from its approved Windows icon.

Run python make-favicon.py <public folder> from a source checkout with Pillow installed.
"""

from base64 import b64encode
from io import BytesIO
from pathlib import Path
from shutil import copyfile
import sys

from PIL import Image


MONITOR_ICON = Path(__file__).resolve().parents[2] / "packaging/windows-monitor/monitor.ico"


def generate(output: Path) -> None:
    # Keep every approved frame so browsers can choose a native size for the tab icon.
    copyfile(MONITOR_ICON, output / "favicon.ico")
    with Image.open(MONITOR_ICON) as icon:
        # Keep the SVG URL for site headers and callers. The embedded frame keeps the original badge artwork.
        png = BytesIO()
        icon.ico.getimage((64, 64)).save(png, format="PNG", optimize=True)
        image = b64encode(png.getvalue()).decode("ascii")
        (output / "favicon.svg").write_text(
            '<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64" viewBox="0 0 64 64">\n'
            f'<image width="64" height="64" href="data:image/png;base64,{image}"/>\n'
            '</svg>\n',
            encoding="ascii",
            newline="\n",
        )

        # Home-screen icons have an opaque background and room for the system's corner mask.
        frame = icon.ico.getimage((256, 256)).convert("RGBA").resize((144, 144), Image.Resampling.LANCZOS)
        touch = Image.new("RGBA", (180, 180), "white")
        touch.alpha_composite(frame, (18, 18))
        touch.convert("RGB").save(output / "apple-touch-icon.png", optimize=True)


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("Usage: python make-favicon.py <public folder>")
    generate(Path(sys.argv[1]))
