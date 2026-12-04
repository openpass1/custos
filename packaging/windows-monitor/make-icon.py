"""Regenerate Monitor's Windows icon beside this script with Python and Pillow."""

from pathlib import Path

from PIL import Image, ImageDraw


def draw(size):
    scale = size / 8
    image = Image.new("RGBA", (size * 8, size * 8))
    canvas = ImageDraw.Draw(image)
    teal = "#167479"

    def point(x, y):
        return x * scale, y * scale

    # Keep the outline of the CUSTOS shield. Its right edge is reflected on the left.
    edge = []
    for i in range(25):
        t = i / 24
        x = 57.6 - 25.6 * t**2
        y = 32 * (1 - t)**2 + 2 * 54.37 * t * (1 - t) + 61.44 * t**2
        edge.append((x, y))
    outline = [(32, 2.56), (57.6, 9.63), *edge,
               *((64 - x, y) for x, y in reversed(edge[:-1])), (6.4, 9.63)]
    canvas.polygon([point(*p) for p in outline], fill=teal)

    canvas.rounded_rectangle((point(17, 18), point(47, 40)), radius=3 * scale, fill="white")
    canvas.rectangle((point(21, 22), point(43, 36)), fill=teal)
    canvas.rectangle((point(29, 39), point(35, 46)), fill="white")
    canvas.rounded_rectangle((point(24, 45), point(40, 49)), radius=2 * scale, fill="white")
    if size >= 32:
        canvas.line([point(24, 29), point(28, 29), point(31, 25), point(34, 33), point(37, 29), point(40, 29)],
                    fill="#b8f5f2", width=round(2 * scale), joint="curve")

    return image.resize((size, size), Image.Resampling.LANCZOS)


if __name__ == "__main__":
    images = [draw(size) for size in (256, 64, 48, 40, 32, 24, 20, 16)]
    images[0].save(Path(__file__).with_name("monitor.ico"), sizes=[image.size for image in images], append_images=images[1:])
