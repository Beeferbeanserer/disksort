"""Draw the DiskSort app icon (three bars on a rounded slab) as icon.ico."""

from pathlib import Path

from PIL import Image, ImageDraw

SIZE = 256
BG_TOP = (109, 109, 232)
BG_BOTTOM = (79, 79, 196)
BAR_HEIGHTS = (0.30, 0.46, 0.62)
BAR_OPACITY = (1.0, 0.74, 0.48)

image = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))

# Vertical gradient background.
gradient = Image.new("RGBA", (SIZE, SIZE))
gdraw = ImageDraw.Draw(gradient)
for y in range(SIZE):
    t = y / (SIZE - 1)
    colour = tuple(round(BG_TOP[i] + (BG_BOTTOM[i] - BG_TOP[i]) * t) for i in range(3))
    gdraw.line([(0, y), (SIZE, y)], fill=colour + (255,))

mask = Image.new("L", (SIZE, SIZE), 0)
ImageDraw.Draw(mask).rounded_rectangle([0, 0, SIZE - 1, SIZE - 1], radius=58, fill=255)
image.paste(gradient, (0, 0), mask)

draw = ImageDraw.Draw(image)
bar_width = 30
gap = 16
total_width = bar_width * 3 + gap * 2
left = (SIZE - total_width) // 2
baseline = 190

for index, (height_ratio, opacity) in enumerate(zip(BAR_HEIGHTS, BAR_OPACITY)):
    height = round(130 * height_ratio)
    x = left + index * (bar_width + gap)
    bar = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    ImageDraw.Draw(bar).rounded_rectangle(
        [x, baseline - height, x + bar_width, baseline], radius=9, fill=(255, 255, 255, 255)
    )
    if opacity < 1.0:
        alpha = bar.split()[3].point(lambda value: round(value * opacity))
        bar.putalpha(alpha)
    image = Image.alpha_composite(image, bar)

# Bars peek past the slab, so re-apply the rounded mask.
final = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
final.paste(image, (0, 0), mask)

out = Path(__file__).resolve().parent.parent / "icon.ico"
final.save(out, sizes=[(256, 256), (128, 128), (64, 64), (48, 48), (32, 32), (16, 16)])
print(f"Wrote {out}")
