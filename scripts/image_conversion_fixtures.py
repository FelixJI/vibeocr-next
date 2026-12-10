"""Synthetic inputs and read-only output/WinUI measurements for #417."""

import argparse
import ctypes
import json
import time
from ctypes import wintypes
from pathlib import Path

import numpy as np
from PIL import Image


def create(root: Path, *, opaque_downscale: bool = False) -> None:
    root.mkdir()
    width, height = 4096, 3072
    y, x = np.ogrid[:height, :width]
    rng = np.random.default_rng(417)
    pixels = np.empty((height, width, 4), dtype=np.uint8)
    noise = rng.integers(-11, 12, (height, width), dtype=np.int16)
    pixels[:, :, 0] = np.clip(
        85 + 43 * np.sin(x / 47 + y / 51) + x // 45 + noise, 0, 255
    )
    pixels[:, :, 1] = np.clip(
        94 + 46 * np.sin(x / 31 - y / 73) + y // 37 + noise, 0, 255
    )
    pixels[:, :, 2] = np.clip(
        100 + 50 * np.cos(y / 61 + x / 59) + x // 66 + noise, 0, 255
    )
    pixels[:, :, 3] = np.broadcast_to(np.minimum(x // 4, 255), (height, width))
    pixels[:, :256, 3] = 0
    Image.fromarray(pixels).save(root / "large-alpha.png")
    pixels[:250, :350, :3] = (240, 20, 28)
    pixels[:250, -350:, :3] = (22, 190, 38)
    pixels[-250:, :350, :3] = (22, 52, 220)
    pixels[-250:, -350:, :3] = (235, 211, 22)
    jpeg = Image.fromarray(pixels[:, :, :3])
    if opaque_downscale:
        jpeg.save(root / "opaque-png.png")
        jpeg.save(root / "opaque-bmp.bmp")
    exif = jpeg.getexif()
    exif[274] = 6
    jpeg.save(root / "large-rotated.jpg", exif=exif, quality=89)
    first = Image.new("RGB", (65, 45), (180, 60, 40))
    second = Image.new("RGB", first.size, (25, 110, 215))
    for name in ("first-frame.gif", "first-page.tiff"):
        first.save(root / name, save_all=True, append_images=[second])
    (root / "corrupt.png").write_bytes(b"\x89PNG\r\n\x1a\ncorrupt")


def inspect(root: Path, *, opaque_downscale: bool = False) -> None:
    expected = {
        "large-alpha_1.png": ("PNG", (4096, 3072)),
        "large-rotated.png": ("PNG", (3072, 4096)),
        "large-alpha.jpg": ("JPEG", (1857, 1203)),
        "large-rotated.jpg": ("JPEG", (1857, 1203)),
        "first-frame.jpg": ("JPEG", (1857, 1203)),
        "first-page.jpg": ("JPEG", (1857, 1203)),
    }
    if opaque_downscale:
        expected.update(
            {f"opaque-{codec}.jpg": ("JPEG", (1857, 1203)) for codec in ("png", "bmp")}
        )
    assert {file.name for file in root.iterdir()} == {"large-alpha.png", *expected}, (
        "Unexpected output files"
    )
    evidence = {}
    for name, (codec, size) in expected.items():
        file = root / name
        with Image.open(file) as image:
            assert image.format == codec and image.size == size
            assert image.getexif().get(274, 1) == 1, f"Residual orientation in {name}"
            rgba = image.convert("RGBA")
            width, height = size
            samples = [
                rgba.getpixel((int(x * width), int(y * height)))
                for x, y in (
                    (0.02, 0.02),
                    (0.98, 0.02),
                    (0.02, 0.98),
                    (0.98, 0.98),
                    (0.01, 0.50),
                    (0.12, 0.50),
                    (0.50, 0.50),
                )
            ]
            if name == "large-alpha_1.png":
                assert (
                    samples[4][3] == 0
                    and 0 < samples[5][3] < 255
                    and samples[6][3] == 255
                )
            if name == "large-alpha.jpg":
                assert min(samples[4][:3]) >= 252, (
                    "Transparent pixels were not composited on white"
                )
            if name.startswith("large-rotated"):
                corners = ((22, 52, 220), (240, 20, 28), (235, 211, 22), (22, 190, 38))
                assert all(
                    max(abs(a - b) for a, b in zip(sample, color, strict=False)) <= 12
                    for sample, color in zip(samples[:4], corners, strict=True)
                ), "EXIF orientation applied incorrectly"
            if name.startswith("opaque-"):
                corners = ((240, 20, 28), (22, 190, 38), (22, 52, 220), (235, 211, 22))
                for sample, color in zip(samples[:4], corners, strict=True):
                    assert (
                        max(abs(a - b) for a, b in zip(sample[:3], color, strict=True))
                        <= 12
                    )
            if name.startswith(("first-frame", "first-page")):
                assert all(
                    max(abs(a - b) for a, b in zip(color, (180, 60, 40), strict=False))
                    <= 12
                    for color in samples
                ), "Expected the first frame or page"
            evidence[name] = {
                "codec": codec,
                "width": width,
                "height": height,
                "samples": samples,
                "bytes": file.stat().st_size,
            }
    print(json.dumps(evidence))


def compare(old: Path, new: Path) -> None:
    evidence = {}
    for source in sorted(old.iterdir()):
        if source.name == "large-alpha.png":
            continue  # Existing sentinel; independently verified during both runs.
        with Image.open(source) as before, Image.open(new / source.name) as after:
            assert before.format == after.format and before.size == after.size
            left = np.asarray(before.convert("RGBA"))
            right = np.asarray(after.convert("RGBA"))
            if source.name.startswith("opaque-"):
                assert np.array_equal(left, right), (
                    f"Opaque downscale changed pixels: {source.name}"
                )
            # Fully transparent RGB is unobservable. Compare alpha independently.
            visible = np.logical_or(left[:, :, 3] != 0, right[:, :, 3] != 0)
            alpha = np.abs(left[:, :, 3].astype(np.int16) - right[:, :, 3])
            color = np.abs(
                left[:, :, :3][visible].astype(np.int16) - right[:, :, :3][visible]
            )
            evidence[source.name] = {
                "alpha_max": int(alpha.max()),
                "rgb_mean": float(color.mean()),
                "rgb_p95": float(np.percentile(color, 95)),
                "rgb_max": int(color.max()),
            }
    print(json.dumps(evidence))


def heartbeat(log: Path, stop: Path, handle: int, expected_pid: int) -> None:
    user32 = ctypes.WinDLL("user32", use_last_error=True)
    owner = user32.GetWindowThreadProcessId
    owner.argtypes = (wintypes.HWND, ctypes.POINTER(wintypes.DWORD))
    owner.restype = wintypes.DWORD
    ping = user32.SendMessageTimeoutW
    ping.argtypes = (
        wintypes.HWND,
        wintypes.UINT,
        wintypes.WPARAM,
        wintypes.LPARAM,
        wintypes.UINT,
        wintypes.UINT,
        ctypes.POINTER(ctypes.c_size_t),
    )
    ping.restype = wintypes.LPARAM
    pid = wintypes.DWORD()
    result = ctypes.c_size_t()
    with log.open("x", encoding="utf-8", buffering=1) as events:
        deadline = time.monotonic() + 600
        while not stop.exists() and time.monotonic() < deadline:
            if not owner(handle, ctypes.byref(pid)) or pid.value != expected_pid:
                break
            start = time.perf_counter()
            at = time.time_ns() // 1_000_000
            responded = bool(ping(handle, 0, 0, 0, 0x0002, 500, ctypes.byref(result)))
            events.write(
                json.dumps(
                    {
                        "at_ms": at,
                        "responded": responded,
                        "duration_ms": (time.perf_counter() - start) * 1000,
                    }
                )
                + "\n"
            )
            time.sleep(0.025)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    for command in ("create", "inspect"):
        sub = commands.add_parser(command)
        sub.add_argument("directory", type=Path)
        sub.add_argument("--opaque-downscale", action="store_true")
    compare_args = commands.add_parser("compare")
    compare_args.add_argument("before", type=Path)
    compare_args.add_argument("after", type=Path)
    watch = commands.add_parser("heartbeat")
    watch.add_argument("log", type=Path)
    watch.add_argument("stop", type=Path)
    watch.add_argument("handle", type=int)
    watch.add_argument("pid", type=int)
    args = parser.parse_args()
    match args.command:
        case "create":
            create(args.directory, opaque_downscale=args.opaque_downscale)
        case "inspect":
            inspect(args.directory, opaque_downscale=args.opaque_downscale)
        case "compare":
            compare(args.before, args.after)
        case "heartbeat":
            heartbeat(args.log, args.stop, args.handle, args.pid)


if __name__ == "__main__":
    main()
