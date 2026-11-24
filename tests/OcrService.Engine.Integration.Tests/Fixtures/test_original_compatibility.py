import ast
import json
import logging
import math
import re
import runpy
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import pikepdf
from PIL import Image


class OriginalCompatibilityTests(unittest.TestCase):
    workspace = Path(__file__).resolve().parents[4]

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory(prefix="sd6-original-compatibility-")
        self.root = Path(self.directory.name)
        self.reference = self.workspace / "paperless-original/paperless-ngx/src"
        if not self.reference.is_dir():
            self.fail("The read-only upstream reference is required for these characterization tests.")

    def tearDown(self):
        self.directory.cleanup()

    def functions(self, relative, names, class_name=None):
        tree = ast.parse((self.reference / relative).read_text())
        nodes = tree.body if class_name is None else next(
            node for node in tree.body if isinstance(node, ast.ClassDef) and node.name == class_name
        ).body
        selected = [node for node in nodes if isinstance(node, ast.FunctionDef) and node.name in names]
        self.assertEqual(set(names), {node.name for node in selected})
        module = ast.parse("from __future__ import annotations\n")
        module.body.extend(selected)
        scope = {"Image": Image, "logger": logging.getLogger(__name__),
                 "PDF_TEXT_MIN_LENGTH": 50, "re": re}
        exec(compile(module, str(self.reference / relative), "exec"), scope)
        return scope

    def test_low_dpi_is_inherited_and_does_not_establish_an_a4_ceiling(self):
        source, output = self.root / "low.jpg", self.root / "low.pdf"
        Image.new("RGB", (1332, 475)).save(source, dpi=(10, 10))
        methods = self.functions("paperless/parsers/tesseract.py", ["get_dpi"], "RasterisedDocumentParser")
        parser = SimpleNamespace(log=logging.getLogger(__name__))
        self.assertEqual(10, methods["get_dpi"](parser, source))
        prepare = runpy.run_path(str(self.workspace / "ocr-service/src/OcrService.Infrastructure/Engines/prepare_image.py"))["prepare"]
        self.assertEqual(0, prepare([str(source), str(output), "image/jpeg", "25000000", "1000", "20971520", "300"]))
        with pikepdf.open(output) as pdf:
            self.assertEqual([0, 0, 9590.4, 3420], [float(value) for value in pdf.pages[0].MediaBox])

    def test_original_missing_dpi_estimates_width_without_capping_page_dimensions(self):
        source = self.root / "missing.jpg"
        Image.new("RGB", (600, 400)).save(source)
        methods = self.functions("paperless/parsers/tesseract.py", ["get_dpi", "calculate_a4_dpi"], "RasterisedDocumentParser")
        parser = SimpleNamespace(log=logging.getLogger(__name__))
        self.assertIsNone(methods["get_dpi"](parser, source))
        self.assertEqual(72, methods["calculate_a4_dpi"](parser, source))

    def test_large_format_jpeg_preserves_physical_dimensions(self):
        source, output = self.root / "large.jpg", self.root / "large.pdf"
        Image.new("RGB", (3000, 1500)).save(source, dpi=(72, 72))
        prepare = runpy.run_path(str(self.workspace / "ocr-service/src/OcrService.Infrastructure/Engines/prepare_image.py"))["prepare"]
        self.assertEqual(0, prepare([str(source), str(output), "image/jpeg", "25000000", "1000", "20971520", ""]))
        with pikepdf.open(output) as pdf:
            self.assertEqual([0, 0, 3000, 1500], list(pdf.pages[0].MediaBox))

    def test_original_decoders_expose_distinct_image_metadata(self):
        methods = self.functions("paperless/parsers/tesseract.py", ["get_dpi"], "RasterisedDocumentParser")
        parser = SimpleNamespace(log=logging.getLogger(__name__))
        for format_name in ("JPEG", "PNG", "TIFF", "WEBP", "BMP", "GIF"):
            with self.subTest(format=format_name):
                source = self.root / format_name
                Image.new("RGB", (60, 40)).save(source, format=format_name, dpi=(150, 150))
                dpi = methods["get_dpi"](parser, source)
                if format_name in ("JPEG", "PNG", "TIFF", "BMP"):
                    self.assertEqual(150, dpi)
                else:
                    self.assertIsNone(dpi)

    def test_unapproved_raster_formats_remain_outside_public_service_capabilities(self):
        profile = json.loads((self.workspace / "ocr-service/contracts/catalog/profiles/general-document.v1.json").read_text())
        self.assertEqual({"application/pdf", "image/jpeg"}, set(profile["input"]["media_types"]))
        for media in ("image/png", "image/tiff", "image/webp", "image/gif", "image/bmp", "image/heic"):
            self.assertNotIn(media, profile["input"]["media_types"])

    def test_original_pdf_text_detection_respects_tags_and_real_text(self):
        methods = self.functions("paperless/parsers/utils.py", ["is_tagged_pdf", "is_born_digital_text"])
        for tagged, text, expected in ((True, "short", True), (True, "", False),
                                       (False, "short", False), (False, "x" * 51, True)):
            with self.subTest(tagged=tagged, text=text):
                path = self.root / "native.pdf"
                with pikepdf.Pdf.new() as pdf:
                    pdf.add_blank_page(page_size=(2000, 1000))
                    pdf.Root.MarkInfo = pikepdf.Dictionary(Marked=tagged)
                    pdf.save(path)
                self.assertEqual(expected, methods["is_born_digital_text"](text, path))

    def test_multipage_tiff_is_an_original_format_without_service_admission(self):
        path = self.root / "two-pages.tif"
        Image.new("RGB", (60, 40)).save(path, save_all=True,
                                        append_images=[Image.new("RGB", (40, 60))], dpi=(150, 150))
        with Image.open(path) as image:
            self.assertEqual(2, image.n_frames)
        methods = self.functions("paperless/parsers/tesseract.py", ["is_image"], "RasterisedDocumentParser")
        self.assertTrue(methods["is_image"](None, "image/tiff"))
        profile = json.loads((self.workspace / "ocr-service/contracts/catalog/profiles/general-document.v1.json").read_text())
        self.assertNotIn("image/tiff", profile["input"]["media_types"])

    def test_invalid_numeric_dpi_is_normalized_or_rejected_without_internal_failure(self):
        source = self.root / "metadata.jpg"
        Image.new("RGB", (600, 400)).save(source, dpi=(150, 150))
        original = source.read_bytes()
        prepare = runpy.run_path(str(self.workspace / "ocr-service/src/OcrService.Infrastructure/Engines/prepare_image.py"))["prepare"]
        real_open = Image.open
        for index, dpi in enumerate((float("nan"), float("inf"), -1, 0)):
            with self.subTest(dpi=dpi):
                def opened(*args, **kwargs):
                    image = real_open(*args, **kwargs)
                    image.info["dpi"] = (dpi, dpi)
                    return image

                output = self.root / f"metadata-{index}.pdf"
                with patch("PIL.Image.open", side_effect=opened):
                    self.assertEqual(0 if math.isfinite(dpi) else 2,
                                     prepare([str(source), str(output), "image/jpeg", "1000000", "10", "1000000", "100"]))
                if math.isfinite(dpi):
                    with pikepdf.open(output) as pdf:
                        self.assertEqual([0, 0, 432, 288], list(pdf.pages[0].MediaBox))
                self.assertEqual(original, source.read_bytes())

    def test_nonnumeric_dpi_is_a_controlled_input_failure(self):
        source = self.root / "invalid.jpg"
        Image.new("RGB", (600, 400)).save(source)
        real_open = Image.open

        def opened(*args, **kwargs):
            image = real_open(*args, **kwargs)
            image.info["dpi"] = ("malformed", "malformed")
            return image

        prepare = runpy.run_path(str(self.workspace / "ocr-service/src/OcrService.Infrastructure/Engines/prepare_image.py"))["prepare"]
        output = self.root / "invalid.pdf"
        with patch("PIL.Image.open", side_effect=opened):
            self.assertEqual(2, prepare([str(source), str(output), "image/jpeg", "1000000", "10", "1000000", "100"]))
        self.assertFalse(output.exists())


if __name__ == "__main__":
    unittest.main()
