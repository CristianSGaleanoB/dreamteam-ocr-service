import argparse
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

import pillow_heif
from PIL import Image
from PIL import ImageDraw
from PIL import ImageFont


def expected(
    root,
    extension,
    media,
    *,
    archive=True,
    pages=1,
    metadata=None,
    date=None,
    frames=None,
):
    value = {
        "media_type": media,
        "archive_policy": "text-only"
        if not archive
        else "auto"
        if media == "application/pdf" or media.startswith("image/")
        else "required",
        "text_contains": ["Invoice 12345"],
        "archive_required": archive,
        "archive_text_contains": ["Invoice 12345"] if archive else [],
        "canonical_page_count": pages,
        "source_frame_count": frames,
        "metadata": metadata or [],
        "date": date,
    }
    (root / ("document" + extension + ".expected.json")).write_text(
        json.dumps(value, indent=2) + "\n"
    )


def generate(root, libreoffice, *, prepare_only=False):
    if root.exists() and any(root.iterdir()):
        raise ValueError("Use a new empty synthetic fixture directory")
    root.mkdir(parents=True, exist_ok=True)
    pillow_heif.register_heif_opener()
    image = Image.new("RGB", (1600, 1000), "white")
    ImageDraw.Draw(image).multiline_text(
        (100, 180),
        "SD6 MULTIFORMAT QUALIFICATION\nInvoice 12345",
        fill="black",
        font=ImageFont.load_default(size=56),
        spacing=40,
    )
    image.save(root / "document.pdf", format="PDF", resolution=150)
    expected(root, ".pdf", "application/pdf")
    for extension, media, kind in [
        (".jpg", "image/jpeg", "JPEG"),
        (".png", "image/png", "PNG"),
        (".tif", "image/tiff", "TIFF"),
        (".tiff", "image/tiff", "TIFF"),
        (".gif", "image/gif", "GIF"),
        (".bmp", "image/bmp", "BMP"),
        (".webp", "image/webp", "WEBP"),
        (".heic", "image/heic", "HEIF"),
    ]:
        image.save(root / ("document" + extension), format=kind, dpi=(150, 150))
        expected(root, extension, media, pages=None, frames=1)
    for extension, media, content in [
        (".txt", "text/plain", "Invoice 12345\nSynthetic café\n"),
        (".csv", "text/csv", 'description,number\n"Invoice 12345",12345\n'),
        (".md", "text/markdown", "# Invoice 12345\n\nSynthetic Markdown text.\n"),
    ]:
        (root / ("document" + extension)).write_text(content, encoding="utf-8")
        expected(root, extension, media, archive=False, pages=None)
    (root / "document.eml").write_bytes(
        b"From: Synthetic <sender@example.invalid>\r\nTo: receiver@example.invalid\r\nSubject: Invoice 12345\r\nDate: Wed, 18 Nov 2026 12:00:00 +0000\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nInvoice 12345\r\nSynthetic qualification message.\r\n"
    )
    expected(
        root,
        ".eml",
        "message/rfc822",
        metadata=[{"key": "subject", "value": "Invoice 12345"}],
        date="2026-11-18T12:00:00.0000000+00:00",
    )
    office = {
        ".doc": ("text", "application/msword"),
        ".docx": (
            "text",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ),
        ".odt": ("text", "application/vnd.oasis.opendocument.text"),
        ".rtf": ("text", "text/rtf"),
        ".xls": ("spreadsheet", "application/vnd.ms-excel"),
        ".xlsx": (
            "spreadsheet",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ),
        ".ods": ("spreadsheet", "application/vnd.oasis.opendocument.spreadsheet"),
        ".ppt": ("presentation", "application/vnd.ms-powerpoint"),
        ".pptx": (
            "presentation",
            "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ),
        ".ppsx": (
            "presentation",
            "application/vnd.openxmlformats-officedocument.presentationml.slideshow",
        ),
        ".odp": ("presentation", "application/vnd.oasis.opendocument.presentation"),
        ".odg": ("drawing", "application/vnd.oasis.opendocument.graphics"),
    }
    with tempfile.TemporaryDirectory(prefix="sd6-office-fixtures-") as temporary:
        scratch = root / "office-sources" if prepare_only else Path(temporary)
        scratch.mkdir(exist_ok=True)
        jobs = []
        for extension, (family, media) in office.items():
            paragraph = "<text:p>Invoice 12345</text:p><text:p>Synthetic qualification document.</text:p>"
            if family == "spreadsheet":
                body = (
                    '<table:table table:name="Synthetic"><table:table-row><table:table-cell office:value-type="string">'
                    + paragraph
                    + "</table:table-cell></table:table-row></table:table>"
                )
            elif family in {"presentation", "drawing"}:
                body = (
                    '<draw:page draw:name="Synthetic"><draw:frame svg:x="1cm" svg:y="1cm" svg:width="20cm" svg:height="10cm"><draw:text-box>'
                    + paragraph
                    + "</draw:text-box></draw:frame></draw:page>"
                )
            else:
                body = paragraph
            media_family = "graphics" if family == "drawing" else family
            document = f"""<?xml version="1.0" encoding="UTF-8"?>
<office:document xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
 xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0" xmlns:table="urn:oasis:names:tc:opendocument:xmlns:table:1.0"
 xmlns:draw="urn:oasis:names:tc:opendocument:xmlns:drawing:1.0" xmlns:svg="urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0"
 xmlns:meta="urn:oasis:names:tc:opendocument:xmlns:meta:1.0" xmlns:dc="http://purl.org/dc/elements/1.1/"
 office:version="1.3" office:mimetype="application/vnd.oasis.opendocument.{media_family}">
<office:meta><meta:initial-creator>SD6 Synthetic</meta:initial-creator><dc:creator>SD6 Synthetic</dc:creator>
<meta:creation-date>2026-11-18T12:00:00Z</meta:creation-date></office:meta><office:body><office:{family}>{body}</office:{family}></office:body></office:document>"""
            suffix = {
                "text": ".fodt",
                "spreadsheet": ".fods",
                "presentation": ".fodp",
                "drawing": ".fodg",
            }[family]
            source = scratch / (extension[1:] + suffix)
            source.write_text(document, encoding="utf-8")
            profile = scratch / "libreoffice-profile"
            export = {
                ".doc": "doc:MS Word 97",
                ".docx": "docx:Office Open XML Text",
                ".xls": "xls:MS Excel 97",
                ".xlsx": "xlsx:Calc MS Excel 2007 XML",
                ".ppt": "ppt:MS PowerPoint 97",
                ".pptx": "pptx:Impress MS PowerPoint 2007 XML",
                ".ppsx": "ppsx:Impress MS PowerPoint 2007 XML AutoPlay",
            }.get(extension, extension[1:])
            jobs.append(
                {"source": source.name, "extension": extension, "export": export}
            )
            if prepare_only:
                expected(
                    root,
                    extension,
                    media,
                    metadata=[{"key": "dc:creator", "value": "SD6 Synthetic"}],
                    date="2026-11-18T12:00:00.0000000+00:00",
                )
                continue
            result = subprocess.run(
                [
                    libreoffice,
                    "--headless",
                    "-env:UserInstallation=" + profile.as_uri(),
                    "--convert-to",
                    export,
                    "--outdir",
                    str(root),
                    str(source),
                ],
                capture_output=True,
                timeout=60,
                check=False,
            )
            converted = root / (source.stem + extension)
            if result.returncode or not converted.is_file():
                raise RuntimeError(
                    "Synthetic fixture conversion failed for " + extension
                )
            converted.rename(root / ("document" + extension))
            expected(
                root,
                extension,
                media,
                metadata=[{"key": "dc:creator", "value": "SD6 Synthetic"}],
                date="2026-11-18T12:00:00.0000000+00:00",
            )
        if prepare_only:
            (scratch / "jobs.json").write_text(json.dumps(jobs, indent=2) + "\n")
    if len(list(root.glob("*.expected.json"))) != 25:
        raise RuntimeError(
            "Expected exactly 25 independently qualified fixture entries"
        )
    sys.stdout.write(
        "Prepared synthetic fixture inputs; Office conversion remains required.\n"
        if prepare_only
        else "Generated 24 legacy-extension fixtures plus Markdown; no extraction/OCR qualification is implied.\n"
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("output", type=Path)
    parser.add_argument("--libreoffice", default=shutil.which("libreoffice"))
    parser.add_argument("--prepare-only", action="store_true")
    args = parser.parse_args()
    if not args.libreoffice and not args.prepare_only:
        parser.error(
            "An existing LibreOffice executable is required for synthetic Office fixtures"
        )
    generate(args.output.resolve(), args.libreoffice, prepare_only=args.prepare_only)
