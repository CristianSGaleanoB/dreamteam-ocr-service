import hashlib
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


class MultiformatProcessingTests(unittest.TestCase):
    helper = (
        Path(__file__).resolve().parents[3]
        / "src/OcrService.Infrastructure/Engines/process_multiformat.py"
    )

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory(prefix="sd6-independent-format-")
        self.root = Path(self.directory.name)

    def tearDown(self):
        self.directory.cleanup()

    def test_office_fixture_preparation_preserves_declared_media_and_metadata(self):
        import runpy
        import xml.etree.ElementTree as ET

        generator = runpy.run_path(
            str(Path(__file__).with_name("generate_multiformat.py"))
        )
        generator["generate"](self.root, None, prepare_only=True)
        self.assertEqual(25, len(list(self.root.glob("*.expected.json"))))
        jobs = json.loads((self.root / "office-sources/jobs.json").read_text())
        self.assertEqual(12, len(jobs))
        office = "{urn:oasis:names:tc:opendocument:xmlns:office:1.0}"
        drawing = ET.parse(self.root / "office-sources/odg.fodg").getroot()
        self.assertEqual(
            "application/vnd.oasis.opendocument.graphics",
            drawing.attrib[office + "mimetype"],
        )
        for job in jobs:
            source = ET.parse(self.root / "office-sources" / job["source"]).getroot()
            self.assertIsNotNone(source.find(office + "meta"))
            self.assertFalse((self.root / ("document" + job["extension"])).exists())

    def test_qualification_certificate_is_private_and_uses_the_gateway_identity(self):
        import runpy
        import ssl
        from unittest.mock import patch

        from cryptography import x509

        helper = runpy.run_path(
            str(Path(__file__).with_name("qualification_inside.py"))
        )
        initialize = helper["initialize"]
        initialize.__globals__["ROOT"] = self.root
        with patch("subprocess.run") as process:
            initialize()
        self.assertEqual("--prepare-only", process.call_args.args[0][-1])
        key = self.root / "tls/server.key"
        self.assertEqual(0o600, key.stat().st_mode & 0o777)
        certificate = self.root / "tls/server.crt"
        parsed = x509.load_pem_x509_certificate(certificate.read_bytes())
        self.assertEqual(
            ["gateway"],
            parsed.extensions.get_extension_for_class(
                x509.SubjectAlternativeName
            ).value.get_values_for_type(x509.DNSName),
        )
        trust = ssl.create_default_context(cafile=str(certificate))
        self.assertEqual(1, trust.cert_store_stats()["x509_ca"])

    def extract(self, content, media, operation="extract"):
        source = self.root / "original"
        output = self.root / "result.json"
        source.write_bytes(content)
        result = subprocess.run(
            [
                sys.executable,
                "-I",
                "-B",
                str(self.helper),
                operation,
                str(source),
                str(output),
                media,
                "1000000",
                "UTC",
            ],
            capture_output=True,
            timeout=15,
            check=False,
        )
        self.assertEqual(0, result.returncode, result.stdout.decode())
        self.assertEqual(
            hashlib.sha256(content).digest(),
            hashlib.sha256(source.read_bytes()).digest(),
        )
        value = json.loads(output.read_text())
        output.unlink()
        return value

    def test_txt_csv_and_markdown_extract_actual_text_without_ocr(self):
        for media in ("text/plain", "text/csv", "application/csv", "text/markdown"):
            with self.subTest(media=media):
                value = self.extract("# Synthetic\nalpha,beta\náé\n".encode(), media)
                self.assertEqual("# Synthetic\nalpha,beta\náé\n", value["text"])

    def test_unicode_bom_invalid_utf8_and_nul_match_existing_text_semantics(self):
        for content, expected in [
            ("Café".encode("utf-16"), "Café"),
            (b"\xef\xbb\xbftext", "text"),
            (b"a\xff\x00b", "a\ufffdb"),
        ]:
            with self.subTest(content=content):
                self.assertEqual(expected, self.extract(content, "text/plain")["text"])

    def test_eml_uses_mature_parser_and_preserves_headers_date_body(self):
        value = self.extract(
            b"From: Synthetic <sender@example.invalid>\r\nTo: receiver@example.invalid\r\nSubject: Synthetic mail\r\nDate: Tue, 17 Nov 2026 12:00:00 +0000\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nRecognizable synthetic body.\r\n",
            "message/rfc822",
        )
        self.assertIn("Subject: Synthetic mail", value["text_prefix"])
        self.assertIn("Recognizable synthetic body.", value["plain_text"])
        self.assertTrue(value["date"].startswith("2026-11-17T12:00:00"))
        self.assertTrue(any(entry["key"] == "subject" for entry in value["metadata"]))
        self.assertTrue((self.root / "headers.html").is_file())
        self.assertIn("2026-11-17 12:00", (self.root / "headers.html").read_text())

    def test_mail_preparation_keeps_local_cid_images_and_removes_active_external_content(
        self,
    ):
        import runpy

        helper = runpy.run_path(str(self.helper))
        rendered = helper["safe_mail_html"](
            '<div><script>alert(1)</script><img src="cid:synthetic" onerror="alert(1)">'
            '<img src="https://example.invalid/private"><iframe src="file:///private"></iframe>'
            "<p>Recognizable synthetic mail text</p></div>",
            {"cid:synthetic": "inline-resource-0"},
        )
        self.assertIn('src="inline-resource-0"', rendered)
        self.assertIn("Recognizable synthetic mail text", rendered)
        for forbidden in ("script", "onerror", "example.invalid", "iframe", "file:"):
            self.assertNotIn(forbidden, rendered)

    def test_pdf_inspection_returns_actual_pages_and_xmp(self):
        import pikepdf

        source = self.root / "sample.pdf"
        with pikepdf.Pdf.new() as pdf:
            pdf.add_blank_page()
            pdf.add_blank_page()
            with pdf.open_metadata() as metadata:
                metadata["dc:title"] = "Synthetic metadata title"
            pdf.save(source)
        value = self.extract(source.read_bytes(), "application/pdf", operation="pdf")
        self.assertEqual(2, value["pages"])
        self.assertTrue(
            any(
                entry["value"] == "Synthetic metadata title"
                for entry in value["metadata"]
            )
        )

    def test_all_registered_image_formats_prepare_real_pdf_without_legacy(self):
        import pikepdf
        import pillow_heif
        from PIL import Image

        pillow_heif.register_heif_opener()
        helper = self.helper.with_name("prepare_multiformat.py")
        for media, kind in [
            ("image/png", "PNG"),
            ("image/tiff", "TIFF"),
            ("image/bmp", "BMP"),
            ("image/gif", "GIF"),
            ("image/webp", "WEBP"),
            ("image/heic", "HEIF"),
        ]:
            with self.subTest(media=media):
                source = self.root / f"source-{kind}"
                output = self.root / f"prepared-{kind}.pdf"
                Image.new("RGB", (64, 48), "green").save(source, format=kind)
                original = source.read_bytes()
                result = subprocess.run(
                    [
                        sys.executable,
                        "-I",
                        "-B",
                        str(helper),
                        str(source),
                        str(output),
                        media,
                        "1000000",
                        "10",
                        "1000000",
                        "150",
                        "ocr",
                    ],
                    capture_output=True,
                    timeout=20,
                    check=False,
                )
                self.assertEqual(0, result.returncode, result.stdout.decode())
                with pikepdf.open(output) as pdf:
                    self.assertEqual(1, len(pdf.pages))
                    embedded = next(iter(pdf.pages[0].images.values()))
                    self.assertEqual((64, 48), (embedded.Width, embedded.Height))
                self.assertEqual(original, source.read_bytes())

    def test_bmp_grayscale_and_bilevel_preserve_pixels_and_mode_specific_dpi(self):
        import pikepdf
        from PIL import Image
        from PIL import ImageDraw

        for image_mode in ["L", "1"]:
            for processing_mode in ["ocr", "off"]:
                with self.subTest(image_mode=image_mode, mode=processing_mode):
                    source = self.root / f"synthetic-{image_mode}-{processing_mode}.bmp"
                    output = source.with_suffix(".pdf")
                    image = Image.new(image_mode, (128, 96), "white")
                    ImageDraw.Draw(image).rectangle((16, 16, 64, 64), fill="black")
                    image.save(source, dpi=(150, 150))
                    original = source.read_bytes()
                    with Image.open(source) as saved:
                        expected_pixels = saved.convert("L").tobytes()
                        embedded_dpi = saved.info["dpi"][0]

                    result = subprocess.run(
                        [
                            sys.executable,
                            "-I",
                            "-B",
                            str(self.helper.with_name("prepare_multiformat.py")),
                            str(source),
                            str(output),
                            "image/bmp",
                            "1000000",
                            "2",
                            "1000000",
                            "200",
                            processing_mode,
                        ],
                        capture_output=True,
                        timeout=20,
                        check=False,
                    )

                    self.assertEqual(0, result.returncode, result.stdout.decode())
                    with pikepdf.open(output) as pdf:
                        self.assertEqual(1, len(pdf.pages))
                        pixels = pikepdf.PdfImage(
                            next(iter(pdf.pages[0].images.values())),
                        ).as_pil_image()
                        self.assertEqual((128, 96), pixels.size)
                        self.assertEqual(expected_pixels, pixels.convert("L").tobytes())
                        dpi = 200 if processing_mode == "off" else round(embedded_dpi)
                        self.assertAlmostEqual(
                            128 / dpi * 72,
                            float(pdf.pages[0].MediaBox[2]),
                            places=3,
                        )
                    self.assertEqual(original, source.read_bytes())

    def test_multiframe_pixel_budget_and_frame_budget_reject_before_output(self):
        from PIL import Image

        source = self.root / "two-frames.tiff"
        Image.new("RGB", (20, 10), "green").save(
            source,
            format="TIFF",
            save_all=True,
            append_images=[Image.new("RGB", (20, 10), "blue")],
        )
        original = source.read_bytes()
        for pixels, frames in ((300, 2), (1000, 1)):
            with self.subTest(pixels=pixels, frames=frames):
                output = self.root / "bounded.pdf"
                result = subprocess.run(
                    [
                        sys.executable,
                        "-I",
                        "-B",
                        str(self.helper.with_name("prepare_multiformat.py")),
                        str(source),
                        str(output),
                        "image/tiff",
                        str(pixels),
                        str(frames),
                        "1000000",
                        "150",
                        "ocr",
                    ],
                    capture_output=True,
                    timeout=20,
                    check=False,
                )
                self.assertEqual(4, result.returncode)
                self.assertFalse(output.exists())
        self.assertEqual(original, source.read_bytes())

    def test_multiframe_images_preserve_every_frame_in_the_prepared_pdf(self):
        import pikepdf
        from PIL import Image

        for kind, media in (
            ("TIFF", "image/tiff"),
            ("GIF", "image/gif"),
            ("WEBP", "image/webp"),
        ):
            with self.subTest(media=media):
                source = self.root / ("frames." + kind.lower())
                output = self.root / (kind + ".pdf")
                Image.new("RGB", (64, 48), "green").save(
                    source,
                    format=kind,
                    save_all=True,
                    append_images=[Image.new("RGB", (64, 48), "blue")],
                    duration=100,
                    lossless=True,
                )
                original = source.read_bytes()
                result = subprocess.run(
                    [
                        sys.executable,
                        "-I",
                        "-B",
                        str(self.helper.with_name("prepare_multiformat.py")),
                        str(source),
                        str(output),
                        media,
                        "1000000",
                        "2",
                        "1000000",
                        "150",
                        "ocr",
                    ],
                    capture_output=True,
                    timeout=20,
                    check=False,
                )
                self.assertEqual(0, result.returncode, result.stdout.decode())
                with pikepdf.open(output) as pdf:
                    self.assertEqual(2, len(pdf.pages))
                    for index, expected in enumerate(((0, 128, 0), (0, 0, 255))):
                        pixels = (
                            pikepdf.PdfImage(
                                next(iter(pdf.pages[index].images.values()))
                            )
                            .as_pil_image()
                            .convert("RGB")
                        )
                        self.assertEqual(expected, pixels.getpixel((10, 10)))
                self.assertEqual(original, source.read_bytes())

    def test_alpha_removal_preserves_underlying_pixels_without_resampling(self):
        import pikepdf
        from PIL import Image

        source = self.root / "alpha.png"
        output = self.root / "alpha.pdf"
        Image.new("RGBA", (64, 48), (20, 40, 60, 0)).save(source)
        original = source.read_bytes()
        result = subprocess.run(
            [
                sys.executable,
                "-I",
                "-B",
                str(self.helper.with_name("prepare_multiformat.py")),
                str(source),
                str(output),
                "image/png",
                "1000000",
                "2",
                "1000000",
                "150",
                "ocr",
            ],
            capture_output=True,
            timeout=20,
            check=False,
        )
        self.assertEqual(0, result.returncode)
        with pikepdf.open(output) as pdf:
            image = pikepdf.PdfImage(
                next(iter(pdf.pages[0].images.values()))
            ).as_pil_image()
            self.assertEqual((64, 48), image.size)
            self.assertEqual((20, 40, 60), image.convert("RGB").getpixel((10, 10)))
        self.assertEqual(original, source.read_bytes())


if __name__ == "__main__":
    unittest.main()
