"""Regenerate Monitor's Windows icon beside this script with Python and Pillow."""

from pathlib import Path

from PIL import Image, ImageDraw


SIZES = (256, 64, 48, 40, 32, 24, 20, 16)
SCRIPT = Path(__file__).resolve()
CLIENT_ICON = SCRIPT.parents[2] / "client/src/Custos.Desktop/Assets/custos.ico"


def draw(client, size):
    original = client.ico.getimage((size, size)).convert("RGBA")
    scale = size / 2  # 16-pixel drawing coordinates, at eight times the target resolution.
    overlay = Image.new("RGBA", (size * 8, size * 8))
    canvas = ImageDraw.Draw(overlay)

    def coordinates(*values):
        return tuple(round(value * scale) for value in values)

    def node(left, top, right, bottom):
        canvas.rectangle(coordinates(left, top, right, bottom), fill="white")

    canvas.rounded_rectangle(
        coordinates(8.15, 7.9, 15.75, 15.62), radius=round(1.7 * scale), fill="white",
    )
    canvas.rounded_rectangle(
        coordinates(8.80, 8.55, 15.10, 14.97), radius=round(1.1 * scale), fill="#102f50",
    )

    # The upper node represents the control panel, linked to two managed machines.
    width = round((.82 if size <= 24 else .59) * scale)
    for branch in (
        [(11.94, 10.85), (11.94, 12.06)],
        [(10.27, 13.03), (10.27, 12.06), (13.61, 12.06), (13.61, 13.03)],
    ):
        canvas.line([coordinates(x, y) for x, y in branch], fill="white", width=width, joint="curve")
    node(11.04, 9.51, 12.83, 11.03)
    node(9.42, 12.98, 11.13, 14.14)
    node(12.75, 12.98, 14.46, 14.14)

    overlay = overlay.resize((size, size), Image.Resampling.LANCZOS)
    # Keep the original facet intact, including its antialiased edge.
    overlay.paste((0, 0, 0, 0), (0, 0, size // 2 + 1, size))
    original.alpha_composite(overlay)
    return original


if __name__ == "__main__":
    with Image.open(CLIENT_ICON) as client:
        frames = [draw(client, size) for size in SIZES]
    frames[0].save(
        SCRIPT.with_name("monitor.ico"),
        format="ICO",
        sizes=[frame.size for frame in frames],
        append_images=frames[1:],
    )
