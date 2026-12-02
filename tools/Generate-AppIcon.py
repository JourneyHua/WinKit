"""Generate WinKit's shared Windows/WPF icon artwork. Requires Pillow >= 10.1.

Run with the bundled Python or any Python with Pillow >= 10.1 installed:
    python tools/Generate-AppIcon.py

Each ICO frame is rendered independently at 8x its target resolution. Windows
receives 32-bit DIB frames through 128px and a PNG-compressed 256px frame.
"""

from __future__ import annotations

import argparse
import math
from io import BytesIO
from pathlib import Path
import struct
import sys
import xml.etree.ElementTree as ET

from PIL import Image, ImageDraw, __version__ as PILLOW_VERSION

if tuple(map(int, PILLOW_VERSION.split(".")[:2])) < (10, 1):
    raise SystemExit(f"Pillow >= 10.1 is required; found {PILLOW_VERSION}. Install with: python -m pip install 'Pillow>=10.1'")


SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)
ASSETS = Path(__file__).resolve().parents[1] / "src" / "WinKit" / "Assets"
SUPERSAMPLE = 8


def render_icon(size: int) -> Image.Image:
    """Draw the selected modular core, with simpler 16-24px contours."""
    side = size * SUPERSAMPLE
    scale = side / 256
    image = Image.new("RGBA", (side, side))

    def paint(mask, fill):
        if isinstance(fill, tuple):
            colors = [tuple(int(color[i:i + 2], 16) for i in (1, 3, 5)) for color in fill]
            gradient = Image.new("RGBA", (256, 256))
            pixels = gradient.load()
            for y in range(256):
                for x in range(256):
                    progress = (0.36 * x + 0.64 * y) / 255
                    pixels[x, y] = tuple(round(colors[0][i] * (1 - progress) + colors[1][i] * progress) for i in range(3)) + (255,)
            layer = gradient.resize((side, side), Image.Resampling.BILINEAR)
        else:
            layer = Image.new("RGBA", (side, side), fill)
        layer.putalpha(mask)
        image.alpha_composite(layer)

    def polygon(points, fill):
        mask = Image.new("L", (side, side))
        ImageDraw.Draw(mask).polygon([(round(x * scale), round(y * scale)) for x, y in points], fill=255)
        paint(mask, fill)

    def rectangle(bounds, radius, fill):
        mask = Image.new("L", (side, side))
        ImageDraw.Draw(mask).rounded_rectangle(
            tuple(round(value * scale) for value in bounds),
            radius=round(radius * scale), fill=255,
        )
        paint(mask, fill)

    def rounded_polygon(points, radius):
        result = []
        for i, vertex in enumerate(points):
            def toward(point):
                dx, dy = point[0] - vertex[0], point[1] - vertex[1]
                ratio = radius / math.hypot(dx, dy)
                return vertex[0] + dx * ratio, vertex[1] + dy * ratio

            a, b = toward(points[i - 1]), toward(points[(i + 1) % len(points)])
            for step in range(9):
                t = step / 8
                result.append(((1 - t) ** 2 * a[0] + 2 * (1 - t) * t * vertex[0] + t * t * b[0],
                               (1 - t) ** 2 * a[1] + 2 * (1 - t) * t * vertex[1] + t * t * b[1]))
        return result

    # A single enclosing core keeps the four modules legible at notification sizes.
    small = size <= 24
    points = rounded_polygon([(128, 16), (226, 72), (226, 184), (128, 240), (30, 184), (30, 72)], 13)
    if not small:
        polygon([(x, y + 6) for x, y in points], "#36358F")
    polygon(points, ("#8B89FF", "#3F51D4"))
    if not small:
        polygon(rounded_polygon([(128, 24), (219, 76), (219, 181), (128, 232), (37, 181), (37, 76)], 10),
                ("#8E9EFF", "#4E55DE"))
    edge = 61 if small else 62
    radius = 10 if small else 11
    rectangle((edge, edge, 122, 122), radius, "#F4F7FF")
    rectangle((135, edge, 195, 122), radius, ("#9EFFF2", "#51D7E9"))
    rectangle((edge, 135, 122, 195), radius, ("#D9DEFF", "#B8C8FF"))
    rectangle((135, 135, 195, 195), radius, "#F4F7FF")
    image = image.resize((size, size), Image.Resampling.LANCZOS)
    # Snap sub-visible ringing at both ends of the intended alpha coverage.
    image.putalpha(image.getchannel("A").point(lambda value: 0 if value <= 2 else 255 if value >= 248 else value))
    return image


def dib_frame(image: Image.Image) -> bytes:
    """Pack BGRA pixels plus an aligned, bottom-up 1-bit AND mask."""
    width, height = image.size
    header = struct.pack("<IIIHHIIIIII", 40, width, height * 2, 1, 32, 0, width * height * 4, 0, 0, 0, 0)
    color = image.tobytes("raw", "BGRA", 0, -1)
    stride = ((width + 31) // 32) * 4
    mask = bytearray(stride * height)
    alpha = image.getchannel("A")
    for y in range(height):
        for x in range(width):
            if alpha.getpixel((x, height - 1 - y)) == 0:
                mask[y * stride + x // 8] |= 1 << (7 - x % 8)
    return header + color + mask


def save_ico(frames: dict[int, Image.Image], destination: Path) -> None:
    payloads = []
    for size, image in frames.items():
        if size == 256:
            stream = BytesIO()
            image.save(stream, format="PNG", optimize=True)
            payloads.append(stream.getvalue())
        else:
            payloads.append(dib_frame(image))
    offset = 6 + len(frames) * 16
    directory = bytearray(struct.pack("<HHH", 0, 1, len(frames)))
    for (size, _), payload in zip(frames.items(), payloads):
        directory += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(payload), offset)
        offset += len(payload)
    destination.write_bytes(directory + b"".join(payloads))


def verify_ico(destination: Path) -> None:
    with Image.open(destination) as icon:
        actual_sizes = icon.ico.sizes()
        assert actual_sizes == {(size, size) for size in SIZES}, actual_sizes
        for size in SIZES:
            frame = icon.ico.getimage((size, size)).convert("RGBA")
            print(size, "corner alpha:", frame.getpixel((0, 0))[3], "alpha range:", frame.getchannel("A").getextrema())
            assert frame.getpixel((0, 0))[3] == 0
            assert frame.getpixel((size // 2, size // 2))[3] == 255
            assert frame.getchannel("A").getextrema() == (0, 255)
    print("Verified ICO frames:", ", ".join(str(size) for size in SIZES))


def verify_native_frames(destination: Path) -> None:
    """Exercise the same Windows HICON API as the tray, then free every handle."""
    if sys.platform != "win32":
        return
    import ctypes
    from ctypes import wintypes

    user32 = ctypes.WinDLL("user32", use_last_error=True)
    create_icon = user32.CreateIconFromResourceEx
    create_icon.argtypes = [ctypes.POINTER(ctypes.c_ubyte), wintypes.DWORD, wintypes.BOOL, wintypes.DWORD, ctypes.c_int, ctypes.c_int, wintypes.UINT]
    create_icon.restype = wintypes.HICON
    destroy_icon = user32.DestroyIcon
    destroy_icon.argtypes = [wintypes.HICON]
    destroy_icon.restype = wintypes.BOOL

    payload = destination.read_bytes()
    count = struct.unpack_from("<H", payload, 4)[0]
    for i in range(count):
        width, _, _, _, _, bits, length, offset = struct.unpack_from("<BBBBHHII", payload, 6 + i * 16)
        size = width or 256
        assert bits == 32
        buffer = (ctypes.c_ubyte * length).from_buffer_copy(payload[offset:offset + length])
        handle = create_icon(buffer, length, True, 0x00030000, size, size, 0)
        if not handle:
            raise ctypes.WinError(ctypes.get_last_error())
        assert destroy_icon(handle), "DestroyIcon failed"
    print(f"Verified Windows native creation/destruction for all {count} frames")


def verify_project_resources() -> None:
    project = ET.parse(ASSETS.parent / "WinKit.csproj").getroot()
    assert project.findtext("PropertyGroup/ApplicationIcon") == "Assets/WinKit.ico"
    resources = {item.attrib["Include"] for item in project.findall("ItemGroup/Resource")}
    assert {"Assets/WinKit.ico", "Assets/WinKit.png"} <= resources
    print("Verified ApplicationIcon and WPF ICO/PNG resource declarations")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--verify-only", action="store_true", help="Check existing assets and project wiring without rewriting artwork")
    args = parser.parse_args()
    if args.verify_only:
        verify_ico(ASSETS / "WinKit.ico")
        verify_native_frames(ASSETS / "WinKit.ico")
        verify_project_resources()
        return

    ASSETS.mkdir(parents=True, exist_ok=True)
    frames = {size: render_icon(size) for size in SIZES}
    icon_path = ASSETS / "WinKit.ico"
    save_ico(frames, icon_path)
    render_icon(512).save(ASSETS / "WinKit.png", optimize=True)
    verify_ico(icon_path)
    verify_native_frames(icon_path)
    verify_project_resources()
    print("Generated:", icon_path)


if __name__ == "__main__":
    main()
