import hashlib
import json
import sys
from pathlib import Path

import pikepdf
from PIL import Image, ImageDraw, ImageFont

root = Path(sys.argv[1])
for blank in (False, True):
    low_dpi = Image.new("RGB", (1332, 475), "white")
    if not blank:
        ImageDraw.Draw(low_dpi).multiline_text(
            (60, 80), "SD6 OCR COMPATIBILITY\nInvoice 12345",
            fill="black", font=ImageFont.load_default(size=64), spacing=40,
        )
    low_dpi.save(root / ("one-dpi-blank.jpg" if blank else "one-dpi-recognition.jpg"),
        format="JPEG", dpi=(1, 1), quality=95)
image = Image.new("RGB", (2480, 3508), "white")
ImageDraw.Draw(image).multiline_text(
    (180, 300),
    "SD6 OCR COMPATIBILITY\nSynthetic test document.\nInvoice 12345.",
    fill="black",
    font=ImageFont.load_default(size=64),
    spacing=60,
)
image.save(root / "recognition.pdf", "PDF", resolution=300)
blank = Image.new("RGB", (2480, 3508), "white")
blank.save(root / "blank.pdf", "PDF", resolution=300)
image.save(
    root / "multiple.pdf", "PDF", resolution=300, save_all=True, append_images=[blank]
)
with pikepdf.open(root / "recognition.pdf") as pdf:
    pdf.Root.AcroForm = pikepdf.Dictionary(
        Fields=pikepdf.Array(
            [
                pdf.make_indirect(
                    pikepdf.Dictionary(FT=pikepdf.Name.Sig, Type=pikepdf.Name.Sig)
                )
            ]
        )
    )
    pdf.save(root / "signed.pdf")
with pikepdf.open(root / "recognition.pdf") as pdf:
    pdf.save(
        root / "encrypted.pdf",
        encryption=pikepdf.Encryption(owner="synthetic", user="synthetic"),
    )
with pikepdf.Pdf.new() as pdf:
    page = pdf.add_blank_page()
    font = pdf.make_indirect(
        pikepdf.Dictionary(
            Type=pikepdf.Name.Font,
            Subtype=pikepdf.Name.Type1,
            BaseFont=pikepdf.Name.Helvetica,
        )
    )
    page.Resources = pikepdf.Dictionary(Font=pikepdf.Dictionary(F1=font))
    page.Contents = pdf.make_stream(
        b"BT /F1 20 Tf 50 500 Td (Synthetic digital text) Tj ET"
    )
    pdf.save(root / "digital.pdf")

    with pikepdf.open(root / "digital.pdf") as digital:
        with pikepdf.open(root / "recognition.pdf") as scanned:
            digital.pages.append(scanned.pages[0])
            digital.save(root / "mixed.pdf")

    with pikepdf.Pdf.new() as pdf:
        page = pdf.add_blank_page()

        font = pdf.make_indirect(
            pikepdf.Dictionary(
                Type=pikepdf.Name.Font,
                Subtype=pikepdf.Name.Type1,
                BaseFont=pikepdf.Name.Helvetica,
            )
        )

        page.Resources = pikepdf.Dictionary(
            Font=pikepdf.Dictionary(F1=font)
        )

        page.Contents = pdf.make_stream(
            b"BT /F1 12 Tf 50 500 Td "
            b"(This synthetic digital document contains more than fifty characters of searchable text.) "
            b"Tj ET"
        )

        pdf.save(root / "digital-long.pdf")

with pikepdf.Pdf.new() as pdf:
    page = pdf.add_blank_page()

    font = pdf.make_indirect(
        pikepdf.Dictionary(
            Type=pikepdf.Name.Font,
            Subtype=pikepdf.Name.Type1,
            BaseFont=pikepdf.Name.Helvetica,
        )
    )

    page.Resources = pikepdf.Dictionary(
        Font=pikepdf.Dictionary(F1=font)
    )

    page.Contents = pdf.make_stream(
        b"BT /F1 20 Tf 50 500 Td (Synthetic digital text) Tj ET"
    )

    pdf.save(root / "digital.pdf")

    with pikepdf.open(root / "digital.pdf") as digital:
        with pikepdf.open(root / "recognition.pdf") as scanned:
            digital.pages.append(scanned.pages[0])
            digital.save(root / "mixed.pdf")


# Untagged PDF with long searchable text.
with pikepdf.Pdf.new() as pdf:
    page = pdf.add_blank_page()

    font = pdf.make_indirect(
        pikepdf.Dictionary(
            Type=pikepdf.Name.Font,
            Subtype=pikepdf.Name.Type1,
            BaseFont=pikepdf.Name.Helvetica,
        )
    )

    page.Resources = pikepdf.Dictionary(
        Font=pikepdf.Dictionary(F1=font)
    )

    page.Contents = pdf.make_stream(
        b"BT /F1 12 Tf 50 500 Td "
        b"(This synthetic digital document contains more than fifty characters of searchable text.) "
        b"Tj ET"
    )

    pdf.save(root / "digital-long.pdf")

    # Untagged PDF with short searchable text.
    with pikepdf.Pdf.new() as pdf:
        page = pdf.add_blank_page()

        font = pdf.make_indirect(
            pikepdf.Dictionary(
                Type=pikepdf.Name.Font,
                Subtype=pikepdf.Name.Type1,
                BaseFont=pikepdf.Name.Helvetica,
            )
        )

        page.Resources = pikepdf.Dictionary(
            Font=pikepdf.Dictionary(F1=font)
        )

        page.Contents = pdf.make_stream(
            b"BT /F1 12 Tf 50 500 Td (Short digital text.) Tj ET"
        )

        pdf.save(root / "digital-short.pdf")


    # Tagged PDF with short searchable text.
    with pikepdf.open(root / "digital-short.pdf") as pdf:
        pdf.Root.MarkInfo = pikepdf.Dictionary(Marked=True)
        pdf.save(root / "tagged-short.pdf")


    # Tagged PDF without searchable text.
    with pikepdf.open(root / "blank.pdf") as pdf:
        pdf.Root.MarkInfo = pikepdf.Dictionary(Marked=True)
        pdf.save(root / "tagged-blank.pdf")

(root / "corrupt.pdf").write_bytes(b"%PDF-1.7\nsynthetic invalid PDF")
manifest = {
    "provenance": "Generated solely by this fixture script and literal synthetic content; no existing samples",
    "generator_sha256": hashlib.sha256(Path(__file__).read_bytes()).hexdigest(),
    "artifacts": {
        p.name: hashlib.sha256(p.read_bytes()).hexdigest()
        for p in sorted(root.glob("*.pdf"))
    },
}
(root / "fixtures.json").write_text(json.dumps(manifest, indent=2) + "\n")
