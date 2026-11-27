"""Independent bounded cloud PDF/raster utilities without local OCR initialization.

CLI operations guard PDF signatures/encryption, estimate raster capacity, inspect
images, prepare image PDFs, assemble Force renditions and merge selected pages.
Utility failures exit with code 2; signature rejection exits with code 3. These
checks do not by themselves establish PDF/A conformance or publish public artifacts.
"""

import sys
import json
import math
import io
from pathlib import Path

import img2pdf
from PIL import Image
from PIL import ImageOps


def assemble(directory, output, expected, maximum_pixels, maximum_bytes):
    """Assemble the exact ordered Force raster-page set into a bounded private PDF.

    Validates each page image against the pixel limit and writes no public artifact.

    Args:
        directory: Caller-owned private workspace.
        output: Private output path in the caller-owned workspace.
        expected: Exact number of raster pages required by preparation.
        maximum_pixels: Finite decoded-pixel limit for each inspected raster page.
        maximum_bytes: Finite assembled PDF byte limit.
    """
    paths = list(Path(directory).glob("force-page-*.png"))
    paths.sort(key=lambda path: int(path.stem.rsplit("-", 1)[1]))
    if len(paths) != expected:
        raise ValueError()
    for path in paths:
        with Image.open(path) as image:
            if image.width * image.height > maximum_pixels:
                raise ValueError()
            image.verify()
    pdf = img2pdf.convert([str(path) for path in paths])
    if len(pdf) > maximum_bytes:
        raise ValueError()
    with Path(output).open("xb") as target:
        target.write(pdf)


def prepare_image(source, output, media, pixel_limit, frame_limit, byte_limit, requested_dpi, mode):
    """Convert supported image frames into a private cloud rendition without importing OCRmyPDF.

    Checks detected format, frame count and aggregate pixels, applies orientation
    and DPI rules, and bounds assembled PDF bytes before exclusive publication.

    Args:
        source: Original private input path.
        output: Private output path in the caller-owned workspace.
        media: Declared source media type whose detected format must match.
        pixel_limit: Finite aggregate decoded-pixel bound supplied by the caller.
        frame_limit: Maximum accepted source frame count.
        byte_limit: Maximum generated PDF bytes.
        requested_dpi: Optional requested image DPI encoded as a CLI string.
        mode: OCR or Off rendition semantics selected by the saved request.
    """
    import pillow_heif

    pillow_heif.register_heif_opener()
    maximum_pixels, maximum_frames, maximum_bytes = int(pixel_limit), int(frame_limit), int(byte_limit)
    Image.MAX_IMAGE_PIXELS = maximum_pixels
    formats = {"image/jpeg": "JPEG", "image/png": "PNG", "image/tiff": "TIFF", "image/gif": "GIF",
               "image/bmp": "BMP", "image/webp": "WEBP", "image/heic": "HEIF"}
    paths = []
    total = 0
    with Image.open(source) as image:
        if image.format != formats[media]:
            raise ValueError()
        frames = getattr(image, "n_frames", 1)
        if not 0 < frames <= maximum_frames:
            raise ValueError()
        for index in range(frames):
            image.seek(index)
            total += image.width * image.height
            if total > maximum_pixels:
                raise ValueError()
            frame = ImageOps.exif_transpose(image.copy())
            if frame.mode in {"RGBA", "P"}:
                frame = frame.convert("RGB")
            elif frame.mode == "LA":
                frame = frame.convert("L")
            embedded = image.info.get("dpi", (None, None))[0]
            embedded = round(embedded) if embedded and math.isfinite(embedded) and embedded >= 10 else None
            requested = int(requested_dpi) if requested_dpi else None
            requested = requested if requested and requested >= 10 else None
            dpi = (requested or embedded) if mode == "off" else (embedded or requested)
            dpi = dpi or max(10, int(frame.width / (21 / 2.54)))
            path = Path(output).with_name(f"cloud-image-{index}.tiff")
            frame.save(path, format="TIFF", dpi=(dpi, dpi))
            paths.append(str(path))

    class BoundedOutput(io.BytesIO):
        """Bound the in-memory cloud image-to-PDF output."""
        def write(self, data):
            """Reject bytes that would exceed the cloud rendition limit.

            Args:
                data: Bytes requested by the PDF writer.

            Returns:
                Number of bytes accepted by the underlying file or memory buffer.

            Raises:
                ValueError: The write would exceed the configured output byte limit.
            """
            if self.tell() + len(data) > maximum_bytes:
                raise ValueError()
            return super().write(data)

    target = BoundedOutput()
    img2pdf.convert(*paths, outputstream=target, engine=img2pdf.Engine.internal)
    with Path(output).open("xb") as stream:
        stream.write(target.getvalue())


if __name__ == "__main__":
    try:
        if sys.argv[1] == "merge-selection":
            import pikepdf

            source, recognized, output, selected = sys.argv[2:]
            selected = int(selected)
            with pikepdf.open(source) as original, pikepdf.open(recognized) as result:
                if not 0 < selected < len(original.pages) or len(result.pages) not in {selected, len(original.pages)}:
                    raise ValueError()
                while len(result.pages) > selected:
                    del result.pages[-1]
                result.pages.extend(original.pages[selected:])
                result.save(output)
        elif sys.argv[1] == "prepare-image":
            prepare_image(*sys.argv[2:])
        elif sys.argv[1] == "inspect-image":
            import pillow_heif

            pillow_heif.register_heif_opener()
            with Image.open(sys.argv[2]) as image:
                frames = getattr(image, "n_frames", 1)
                if not 0 < frames <= int(sys.argv[5]):
                    raise ValueError()
                total_pixels = 0
                direct = True
                for frame in range(frames):
                    image.seek(frame)
                    direct = direct and 50 <= image.width <= 10000 and 50 <= image.height <= 10000
                    total_pixels += image.width * image.height
                    if total_pixels > int(sys.argv[4]):
                        raise ValueError()
                    image.load()
            Path(sys.argv[3]).write_text(json.dumps({"frames": frames, "direct_eligible": direct}), encoding="utf-8")
        elif sys.argv[1] in {"guard-pdf", "check-raster"}:
            import pikepdf

            with pikepdf.open(sys.argv[2]) as pdf:
                if pdf.is_encrypted:
                    raise ValueError()
                if any(isinstance(obj, pikepdf.Dictionary) and
                       (str(obj.get("/FT", "")) == "/Sig" or str(obj.get("/Type", "")) == "/Sig")
                       for obj in pdf.objects):
                    sys.exit(3)
                if sys.argv[1] == "check-raster":
                    total = 0
                    for page in pdf.pages:
                        box = page.obj.get("/CropBox", page.mediabox)
                        unit = float(page.obj.get("/UserUnit", 1))
                        width, height = float(box[2])-float(box[0]), float(box[3])-float(box[1])
                        if min(width, height, unit) <= 0 or not all(map(math.isfinite, [width, height, unit])):
                            raise ValueError()
                        total += math.ceil(width*unit*int(sys.argv[3])/72)*math.ceil(height*unit*int(sys.argv[3])/72)
                        if total > int(sys.argv[4]):
                            raise ValueError()
        else:
            assemble(sys.argv[1], sys.argv[2], *map(int, sys.argv[3:]))
    except Exception:
        sys.exit(2)
