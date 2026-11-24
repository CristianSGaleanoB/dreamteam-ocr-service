import hashlib
import io
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

import pikepdf
from PIL import Image, ImageOps


class ImagePreparationTests(unittest.TestCase):
    helper = (
        Path(__file__).resolve().parents[3]
        / "src/OcrService.Infrastructure/Engines/prepare_image.py"
    )

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory(prefix="sd6-jpeg-preparation-")
        self.root = Path(self.directory.name)
        self.source = self.root / "original"
        self.output = self.root / "prepared.pdf"

    def tearDown(self):
        self.directory.cleanup()

    def run_helper(
        self,
        media="image/jpeg",
        pixels=1000000,
        output_bytes=1000000,
        dpi="",
        frames=10,
        mode="ocr",
    ):
        return subprocess.run(
            [
                sys.executable,
                "-I",
                "-B",
                str(self.helper),
                str(self.source),
                str(self.output),
                media,
                str(pixels),
                str(frames),
                str(output_bytes),
                str(dpi),
            ]
            + ([mode] if mode != "ocr" else []),
            capture_output=True,
            timeout=15,
            check=False,
        )

    def image(self, mode="RGB", orientation=1, dpi=(150, 150)):
        exif = Image.Exif()
        exif[274] = orientation
        options = {"exif": exif} if orientation != 1 else {}
        if dpi is not None:
            options["dpi"] = dpi
        Image.new(mode, (600, 400)).save(self.source, format="JPEG", **options)

    def test_preparation_preserves_source_and_produces_structural_pdf(self):
        for mode in ("RGB", "L", "CMYK"):
            with self.subTest(mode=mode):
                self.image(mode=mode)
                original = hashlib.sha256(self.source.read_bytes()).digest()
                result = self.run_helper()
                self.assertEqual(0, result.returncode, result.stdout.decode())
                self.assertEqual(
                    original, hashlib.sha256(self.source.read_bytes()).digest()
                )
                with pikepdf.open(self.output) as pdf:
                    self.assertEqual(1, len(pdf.pages))
                    self.assertEqual([0, 0, 288, 192], list(pdf.pages[0].MediaBox))
                self.output.unlink()

    def test_orientation_is_applied_to_working_rendition_only(self):
        self.image(orientation=6)
        original = self.source.read_bytes()
        self.assertEqual(0, self.run_helper().returncode)
        self.assertEqual(original, self.source.read_bytes())
        with pikepdf.open(self.output) as pdf:
            self.assertEqual([0, 0, 192, 288], list(pdf.pages[0].MediaBox))

    def test_detailed_jpeg_is_embedded_without_downsampling_or_recompression(self):
        for mode in ("ocr", "off"):
            for dpi in (None, (10, 10), (300, 300), (1200, 1200)):
                with self.subTest(mode=mode, dpi=dpi):
                    image = Image.new("RGB", (600, 400))
                    image.putdata(
                        [
                            ((x * 31) % 256, (y * 37) % 256, (x + y) % 256)
                            for y in range(400)
                            for x in range(600)
                        ]
                    )
                    image.save(
                        self.source, format="JPEG", **({"dpi": dpi} if dpi else {})
                    )
                    original = self.source.read_bytes()
                    self.assertEqual(0, self.run_helper(mode=mode).returncode)
                    with pikepdf.open(self.output) as pdf:
                        embedded = next(iter(pdf.pages[0].images.values()))
                        self.assertEqual((600, 400), (embedded.Width, embedded.Height))
                        self.assertEqual(pikepdf.Name.DCTDecode, embedded.Filter)
                        self.assertEqual(original, embedded.read_raw_bytes())
                    self.assertEqual(original, self.source.read_bytes())
                    self.output.unlink()

    def test_oriented_jpeg_preserves_all_decoded_pixels(self):
        for orientation in range(2, 9):
            with self.subTest(orientation=orientation):
                image = Image.new("RGB", (600, 400))
                image.putdata(
                    [
                        ((x * 31) % 256, (y * 37) % 256, (x + y) % 256)
                        for y in range(400)
                        for x in range(600)
                    ]
                )
                exif = Image.Exif()
                exif[274] = orientation
                image.save(self.source, format="JPEG", exif=exif, dpi=(150, 150))
                original = self.source.read_bytes()
                with Image.open(io.BytesIO(original)) as decoded:
                    expected = ImageOps.exif_transpose(decoded)
                    self.assertEqual(0, self.run_helper().returncode)
                    with pikepdf.open(self.output) as pdf:
                        embedded = pikepdf.PdfImage(
                            next(iter(pdf.pages[0].images.values()))
                        ).as_pil_image()
                        self.assertEqual(expected.size, embedded.size)
                        self.assertEqual(expected.tobytes(), embedded.tobytes())
                self.assertEqual(original, self.source.read_bytes())
                self.output.unlink()

    def test_missing_dpi_uses_configured_resolution(self):
        self.image(dpi=None)
        self.assertEqual(0, self.run_helper(dpi=100).returncode)
        with pikepdf.open(self.output) as pdf:
            self.assertEqual([0, 0, 432, 288], list(pdf.pages[0].MediaBox))

    def test_embedded_dpi_precedes_configured_resolution(self):
        self.image(dpi=(150, 150))
        self.assertEqual(0, self.run_helper(dpi=100).returncode)
        with pikepdf.open(self.output) as pdf:
            self.assertEqual([0, 0, 288, 192], list(pdf.pages[0].MediaBox))

    def test_unusable_embedded_dpi_uses_requested_or_existing_estimate_without_resampling(
        self,
    ):
        for density in (1, 2, 9):
            for requested in ("", 100):
                with self.subTest(density=density, requested=requested):
                    self.output.unlink(missing_ok=True)
                    Image.new("RGB", (1332, 475), "white").save(
                        self.source,
                        format="JPEG",
                        dpi=(density, density),
                    )
                    original = self.source.read_bytes()
                    self.assertEqual(0, self.run_helper(dpi=requested).returncode)
                    selected = requested or int(1332 / (21 / 2.54))
                    with pikepdf.open(self.output) as pdf:
                        self.assertEqual(1, pdf.pages[0].obj.get("/UserUnit", 1))
                        self.assertAlmostEqual(
                            1332 * 72 / selected,
                            float(pdf.pages[0].MediaBox[2]),
                            places=3,
                        )
                        embedded = next(iter(pdf.pages[0].images.values()))
                        self.assertEqual((1332, 475), (embedded.Width, embedded.Height))
                        self.assertEqual(original, embedded.read_raw_bytes())
                    self.assertEqual(original, self.source.read_bytes())
                    self.output.unlink()

    def test_one_dpi_image_survives_actual_ocrmypdf_ghostscript_rasterization(self):
        from types import SimpleNamespace

        from ocrmypdf._exec.ghostscript import rasterize_pdf
        from ocrmypdf._pipeline import calculate_raster_dpi
        from ocrmypdf.pdfinfo import PdfInfo
        from ocrmypdf.pluginspec import GhostscriptRasterDevice

        for orientation in (1, 6):
            with self.subTest(orientation=orientation):
                exif = Image.Exif()
                exif[274] = orientation
                Image.new("RGB", (1332, 475), "white").save(
                    self.source,
                    format="JPEG",
                    dpi=(1, 1),
                    exif=exif,
                )
                self.assertEqual(0, self.run_helper().returncode)
                page = PdfInfo(self.output, max_workers=1)[0]
                context = SimpleNamespace(
                    pageinfo=page, options=SimpleNamespace(oversample=0)
                )
                canvas_dpi, page_dpi = calculate_raster_dpi(context)
                self.assertGreaterEqual(canvas_dpi.x, 10)
                output = self.root / "raster.png"
                rasterize_pdf(
                    self.output,
                    output,
                    raster_device=GhostscriptRasterDevice.PNG16M,
                    raster_dpi=canvas_dpi,
                    page_dpi=page_dpi,
                )
                expected = (1332, 475) if orientation == 1 else (475, 1332)
                with Image.open(output) as raster:
                    self.assertLessEqual(abs(raster.width - expected[0]), 1)
                    self.assertLessEqual(abs(raster.height - expected[1]), 1)
                self.output.unlink()

    def test_upstream_one_dpi_post_render_resize_reproduces_reported_tenfold_loss(self):
        from subprocess import CompletedProcess
        from unittest.mock import patch

        from ocrmypdf._exec.ghostscript import rasterize_pdf
        from ocrmypdf.helpers import Resolution
        from ocrmypdf.pluginspec import GhostscriptRasterDevice

        output = self.root / "synthetic-gs-raster.png"

        def rendered(*args, **kwargs):
            Image.new("RGB", (1332, 475), "white").save(output)
            return CompletedProcess(args[0], 0, b"", b"")

        with patch("ocrmypdf._exec.ghostscript.run", side_effect=rendered):
            rasterize_pdf(
                self.root / "synthetic.pdf",
                output,
                raster_device=GhostscriptRasterDevice.PNG16M,
                raster_dpi=Resolution(1, 1),
                page_dpi=Resolution(10, 10),
            )
        with Image.open(output) as raster:
            self.assertEqual((133, 48), raster.size)

    def test_off_mode_configured_dpi_precedes_metadata_and_stamps_pdfa(self):
        self.image(dpi=(150, 150))
        self.assertEqual(0, self.run_helper(dpi=100, mode="off").returncode)
        with pikepdf.open(self.output) as pdf:
            self.assertEqual([0, 0, 432, 288], list(pdf.pages[0].MediaBox))
            with pdf.open_metadata() as metadata:
                self.assertEqual("2", metadata["pdfaid:part"])
                self.assertEqual("B", metadata["pdfaid:conformance"])

    def test_off_mode_missing_dpi_uses_img2pdf_semantics(self):
        import img2pdf

        self.image(dpi=None)
        self.assertEqual(0, self.run_helper(mode="off").returncode)
        with pikepdf.open(self.output) as pdf:
            self.assertAlmostEqual(
                600 * 72 / img2pdf.default_dpi,
                float(pdf.pages[0].MediaBox[2]),
                places=4,
            )

    def test_off_mode_orientation_preserves_anisotropic_physical_dimensions(self):
        self.image(dpi=(150, 300), orientation=6)
        original = self.source.read_bytes()
        self.assertEqual(0, self.run_helper(mode="off").returncode)
        with pikepdf.open(self.output) as pdf:
            self.assertEqual([0, 0, 96, 288], list(pdf.pages[0].MediaBox))
        self.assertEqual(original, self.source.read_bytes())

    def test_unusually_high_embedded_dpi_remains_supported(self):
        for dpi in (1200, 65535):
            with self.subTest(dpi=dpi):
                self.image(dpi=(dpi, dpi))
                self.assertEqual(0, self.run_helper().returncode)
                with pikepdf.open(self.output) as pdf:
                    self.assertAlmostEqual(
                        600 * 72 / dpi, float(pdf.pages[0].MediaBox[2]), places=4
                    )
                    self.assertAlmostEqual(
                        400 * 72 / dpi, float(pdf.pages[0].MediaBox[3]), places=4
                    )
                self.output.unlink()

    def test_zero_density_metadata_uses_configured_resolution(self):
        self.image(dpi=(0, 0))
        self.assertEqual(0, self.run_helper(dpi=100).returncode)
        with pikepdf.open(self.output) as pdf:
            self.assertEqual([0, 0, 432, 288], list(pdf.pages[0].MediaBox))

    def test_jpeg_at_pixel_and_frame_limits_is_accepted(self):
        self.image()
        self.assertEqual(0, self.run_helper(pixels=600 * 400, frames=1).returncode)

    def test_nonpositive_preparation_limits_are_rejected(self):
        self.image()
        for limits in ({"pixels": 0}, {"frames": 0}, {"output_bytes": 0}):
            with self.subTest(limits=limits):
                self.assertEqual(4, self.run_helper(**limits).returncode)
                self.assertFalse(self.output.exists())

    def test_unknown_media_is_controlled(self):
        self.image()
        self.assertEqual(3, self.run_helper(media="image/png").returncode)
        self.assertFalse(self.output.exists())

    def test_mislabeled_content_is_rejected(self):
        Image.new("RGB", (10, 10)).save(self.source, format="PNG")
        self.assertEqual(2, self.run_helper().returncode)
        self.assertFalse(self.output.exists())

    def test_truncated_jpeg_is_rejected(self):
        self.image()
        self.source.write_bytes(self.source.read_bytes()[:100])
        self.assertEqual(2, self.run_helper().returncode)
        self.assertFalse(self.output.exists())

    def test_pixel_limit_cannot_be_bypassed(self):
        self.image()
        self.assertEqual(4, self.run_helper(pixels=100).returncode)
        self.assertFalse(self.output.exists())

    def test_output_limit_is_enforced(self):
        self.image()
        self.assertNotEqual(0, self.run_helper(output_bytes=10).returncode)
        self.assertLessEqual(self.output.stat().st_size, 10)


if __name__ == "__main__":
    unittest.main()
