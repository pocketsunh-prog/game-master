"""Screenshot encoder and capture tests (Windows)."""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from gamemaster.screenshot import (  # noqa: E402
    ScreenCaptureError,
    capture,
    encode_png,
    parse_region,
)

HAS_SCREENSHOT = sys.platform == "win32"
if HAS_SCREENSHOT:
    from gamemaster.screenshot import default_screenshot_dir  # noqa: E402


class PngTests(unittest.TestCase):
    def test_encode_tiny_image(self):
        # 2x2 BGRA: red, green / blue, white
        bgra = bytes(
            [
                0, 0, 255, 255,   # red
                0, 255, 0, 255,   # green
                255, 0, 0, 255,   # blue
                255, 255, 255, 255,  # white
            ]
        )
        png = encode_png(2, 2, bgra)
        self.assertTrue(png.startswith(b"\x89PNG\r\n\x1a\n"))
        try:
            from PIL import Image
            import io

            image = Image.open(io.BytesIO(png)).convert("RGB")
            self.assertEqual(image.size, (2, 2))
            self.assertEqual(image.getpixel((0, 0)), (255, 0, 0))
            self.assertEqual(image.getpixel((1, 0)), (0, 255, 0))
            self.assertEqual(image.getpixel((0, 1)), (0, 0, 255))
            self.assertEqual(image.getpixel((1, 1)), (255, 255, 255))
        except ImportError:
            pass

    def test_encode_rejects_short_buffer(self):
        with self.assertRaises(ScreenCaptureError):
            encode_png(4, 4, b"\x00" * 8)

    def test_parse_region_forms(self):
        self.assertEqual(parse_region([1, 2, 3, 4]), (1, 2, 3, 4))
        self.assertEqual(
            parse_region({"x": 1, "y": 2, "width": 3, "height": 4}),
            (1, 2, 3, 4),
        )
        self.assertEqual(
            parse_region({"x": 1, "y": 2, "w": 3, "h": 4}), (1, 2, 3, 4)
        )
        with self.assertRaises(ScreenCaptureError):
            parse_region([0, 0, 0, 10])
        with self.assertRaises(ScreenCaptureError):
            parse_region("nope")


@unittest.skipUnless(HAS_SCREENSHOT, "screen capture needs Windows")
class CaptureTests(unittest.TestCase):
    def test_capture_region_to_png(self):
        with tempfile.TemporaryDirectory() as temp:
            target = Path(temp) / "region.png"
            try:
                shot = capture(region=[0, 0, 80, 60], path=target)
            except ScreenCaptureError as exc:
                self.skipTest(f"screen capture unavailable: {exc}")
            self.assertEqual((shot.width, shot.height), (80, 60))
            self.assertEqual(shot.x, 0)
            self.assertEqual(shot.y, 0)
            self.assertTrue(target.exists())
            self.assertTrue(shot.png.startswith(b"\x89PNG\r\n\x1a\n"))
            self.assertGreater(len(shot.base64), 100)
            try:
                from PIL import Image

                image = Image.open(target)
                self.assertEqual(image.size, (80, 60))
                image.verify()
            except ImportError:
                pass

    def test_default_screenshot_dir_is_under_temp(self):
        self.assertIn("gamemaster-mcp", str(default_screenshot_dir()))


if __name__ == "__main__":
    unittest.main()
