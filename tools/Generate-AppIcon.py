"""Generate WinKit's shared Windows/WPF icon artwork. Requires Pillow only.

Run with the bundled Python or any Python with Pillow installed:
    python tools/Generate-AppIcon.py

Each ICO frame is rendered independently at 8x its target resolution. Windows
receives 32-bit DIB frames through 128px and a PNG-compressed 256px frame.
"""

from __future__ import annotations

import argparse
from io import BytesIO
from pathlib import Path
import struct
import sys
import xml.etree.ElementTree as ET

from PIL import Image, ImageDraw, ImageFont


SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)
ASSETS = Path(__file__).resolve().parents[1] / "src" / "WinKit" / "Assets"
SUPERSAMPLE = 8


def render_icon(size: int) -> Image.Image:
    """Draw the same hand-built monogram with an optically heavier small W."""
    scale = size * SUPERSAMPLE / 256
    side = size * SUPERSAMPLE

    def box(values):
        return tuple(round(value * scale) for value in values)

    # A small transparent gutter keeps the silhouette clear in both light and
    # dark taskbars; the blue fills almost the full area at notification sizes.
    gutter = 8 if size <= 24 else 12
    radius = 47 if size <= 24 else 51
    mask = Image.new("L", (side, side))
    ImageDraw.Draw(mask).rounded_rectangle(
        box((gutter, gutter, 256 - gutter, 256 - gutter)),
        radius=round(radius * scale),
        fill=255,
    )

    # A restrained azure-to-royal gradient gives the tile depth without
    # relying on details that disappear when Windows chooses a smaller frame.
    # Smooth color needs fewer samples than the silhouette and letter edges.
    gradient_side = 256
    image = Image.new("RGBA", (gradient_side, gradient_side))
    pixels = image.load()
    for y in range(gradient_side):
        for x in range(gradient_side):
            progress = min(1.0, max(0.0, (0.36 * x + 0.64 * y) / (gradient_side - 1)))
            glow = max(0.0, 1.0 - ((x / gradient_side - 0.23) ** 2 + (y / gradient_side - 0.12) ** 2) ** 0.5 * 1.6)
            pixels[x, y] = (
                round(42 - 16 * progress + 5 * glow),
                round(132 - 54 * progress + 6 * glow),
                round(241 - 25 * progress + 5 * glow),
                255,
            )
    image = image.resize((side, side), Image.Resampling.BILINEAR)
    image.putalpha(mask)

    draw = ImageDraw.Draw(image)
    if size >= 32:
        # The inset highlight follows the tile; never an external drop shadow.
        draw.rounded_rectangle(
            box((gutter + 1, gutter + 1, 255 - gutter, 255 - gutter)),
            radius=round((radius - 1) * scale),
            outline=(117, 186, 255, 96),
            width=max(1, round(1.2 * scale)),
        )

    # Custom geometry, rather than a system font, makes the identity portable.
    # The W has open counters and wide white stems at 16px.
    points = [
        (48, 81), (74, 81), (93, 145), (115, 99), (137, 99),
        (160, 145), (181, 81), (207, 81), (174, 181),
        (149, 181), (126, 135), (103, 181), (78, 181),
    ]
    if size <= 24:
        points = [
            (43, 79), (72, 79), (92, 145), (114, 98), (138, 98),
            (160, 145), (182, 79), (211, 79), (176, 183),
            (148, 183), (126, 139), (104, 183), (76, 183),
        ]
    draw.polygon([box(point) for point in points], fill=(255, 255, 255, 255))

    # A short mint signal sits above the right stem. It stays distinct from
    # the white letter even in the optically adjusted smallest frames.
    draw.rounded_rectangle(
        box((176, 52, 211, 66)),
        radius=round(7 * scale),
        fill=(93, 239, 207, 255),
    )
    image = image.resize((size, size), Image.Resampling.LANCZOS)
    # Remove sub-visible Lanczos ringing in fully transparent outside pixels.
    image.putalpha(image.getchannel("A").point(lambda value: 0 if value <= 2 else value))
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


def save_preview(frames: dict[int, Image.Image], destination: Path) -> None:
    """Show actual-size small frames on light/dark surfaces plus large artwork."""
    preview = Image.new("RGB", (880, 520), "#f1f5fb")
    draw = ImageDraw.Draw(preview)
    draw.rounded_rectangle((20, 20, 338, 500), radius=24, fill="#ffffff")
    preview.paste(render_icon(256), (51, 72), render_icon(256))
    font = ImageFont.load_default(size=23)
    small = ImageFont.load_default(size=15)
    draw.text((51, 354), "WinKit", font=font, fill="#153d71")
    draw.text((51, 392), "One identity, every surface", font=small, fill="#64748b")
    draw.text((376, 39), "Native icon sizes", font=font, fill="#153d71")
    draw.rounded_rectangle((362, 88, 860, 260), radius=20, fill="#ffffff")
    draw.rounded_rectangle((362, 286, 860, 458), radius=20, fill="#172338")
    positions = (386, 449, 516, 586, 662, 748)
    for position, size in zip(positions, SIZES[:6]):
        for y, color in ((140, "#64748b"), (338, "#adbed6")):
            frame = frames[size]
            preview.paste(frame, (position, y + (48 - size) // 2), frame)
            draw.text((position, y + 69), str(size), font=small, fill=color)
    draw.text((376, 483), "16 / 20 / 24 / 32 / 40 / 48 / 64 / 128 / 256 px", font=small, fill="#64748b")
    preview.save(destination, optimize=True)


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
    print("Verified Windows native creation/destruction for all 9 frames")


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
    save_preview(frames, ASSETS / "WinKit-preview.png")
    verify_ico(icon_path)
    verify_native_frames(icon_path)
    verify_project_resources()
    print("Generated:", icon_path)


if __name__ == "__main__":
    main()
