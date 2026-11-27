"""Bounded local JPEG-to-PDF preparation invoked by the .NET process runner.

This helper performs no recognition, transport or durable coordination. Exit codes
distinguish unsupported input, invalid/oversized content and missing dependencies;
the caller owns process cancellation and removal of the private workspace.
"""

import math
import sys
import warnings
from pathlib import Path

MINIMUM_RASTER_DPI = 10


def usable_dpi(value):
    """Return a rounded finite DPI at or above the supported raster minimum.

    Args:
        value: Embedded or requested raster DPI to check for finiteness and minimum size.

    Returns:
        Rounded supported DPI, or None when absent, nonfinite or too small.
    """
    return (
        round(value)
        if value and math.isfinite(value) and value >= MINIMUM_RASTER_DPI
        else None
    )


def prepare(arguments):
    """Validate the declared JPEG and write a bounded private PDF rendition.

    OCR mode prefers embedded resolution; Off preserves the implemented requested-DPI
    behavior and attempts optional PDF/A metadata stamping. The function maps known
    input/dependency failures to numeric exit codes rather than publishing exceptions.

    Args:
        arguments: Fixed CLI arguments supplied by the .NET utility adapter.

    Returns:
        Zero on success; a safe input, capability, capacity or dependency exit code otherwise.
    """
    try:
        import img2pdf
        from PIL import Image, ImageFile, ImageOps
    except ImportError:
        return 6
    (
        source,
        output,
        media_type,
        pixel_limit,
        frame_limit,
        output_limit,
        requested_dpi,
        *modes,
    ) = arguments
    if len(modes) > 1 or modes and modes[0] not in {"ocr", "off"}:
        return 3
    off = modes == ["off"]
    formats = {"image/jpeg": "JPEG"}
    expected_format = formats.get(media_type)
    if expected_format is None:
        return 3
    maximum_pixels = int(pixel_limit)
    maximum_frames = int(frame_limit)
    maximum_output = int(output_limit)
    if min(maximum_pixels, maximum_frames, maximum_output) <= 0:
        return 4
    Image.MAX_IMAGE_PIXELS = maximum_pixels
    ImageFile.LOAD_TRUNCATED_IMAGES = False
    warnings.simplefilter("error", Image.DecompressionBombWarning)
    try:
        with Image.open(source) as image:
            if image.format != expected_format:
                return 2
            width, height = image.size
            if width <= 0 or height <= 0 or width * height > maximum_pixels:
                return 4
            if getattr(image, "n_frames", 1) > maximum_frames:
                return 4
            image.verify()
        with Image.open(source) as image:
            image.load()
            embedded_dpi = image.info.get("dpi", (None, None))[0]
            embedded_resolution = usable_dpi(embedded_dpi)
            requested_resolution = (
                usable_dpi(int(requested_dpi)) if requested_dpi else None
            )
            estimated_resolution = max(MINIMUM_RASTER_DPI, int(width / (21 / 2.54)))
            dpi = (
                (
                    requested_resolution
                    or (
                        estimated_resolution
                        if (embedded_dpi is not None and embedded_resolution is None)
                        or (requested_dpi and requested_resolution is None)
                        else None
                    )
                )
                if off
                else embedded_resolution or requested_resolution or estimated_resolution
            )
            if dpi is not None and dpi <= 0:
                return 2
            orientation = image.getexif().get(274, 1)
            prepared_source = source
            if orientation != 1:
                normalized = ImageOps.exif_transpose(image)
                prepared_source = str(Path(output).with_suffix(".tiff"))
                resolution = (dpi, dpi) if dpi else image.info.get("dpi")
                if dpi is None and resolution and orientation in {5, 6, 7, 8}:
                    resolution = tuple(reversed(resolution))
                normalized.save(
                    prepared_source,
                    format="TIFF",
                    **({"dpi": resolution} if resolution else {}),
                )
            with open(output, "xb") as stream:

                class BoundedOutput:
                    """Enforce the PDF byte limit while img2pdf writes to the exclusive output file."""
                    def write(self, data):
                        """Reject a write that would exceed the configured PDF limit before forwarding bytes.

                        Args:
                            data: Bytes requested by the PDF writer.

                        Returns:
                            Number of bytes accepted by the underlying file or memory buffer.

                        Raises:
                            ValueError: The write would exceed the configured output byte limit.
                        """
                        if stream.tell() + len(data) > maximum_output:
                            raise ValueError("OUTPUT_LIMIT")
                        return stream.write(data)

                    def tell(self):
                        """Return the underlying file offset required by the PDF writer."""
                        return stream.tell()

                img2pdf.convert(
                    prepared_source,
                    outputstream=BoundedOutput(),
                    layout_fun=img2pdf.get_fixed_dpi_layout_fun((dpi, dpi))
                    if dpi
                    else img2pdf.default_layout_fun,
                    engine=img2pdf.Engine.internal,
                )
        if off:
            stamp_pdfa(output, maximum_output)
        return 0
    except (Image.DecompressionBombError, Image.DecompressionBombWarning):
        return 4
    except (OSError, ValueError, OverflowError, SyntaxError, KeyError, TypeError):
        return 2


def stamp_pdfa(output, maximum_output):
    """Attempt sRGB output-intent and PDF/A-2b metadata stamping within the output bound.

    This best-effort compatibility step suppresses the listed stamping failures.
    It is not an independent PDF/A conformance check.

    Args:
        output: Private output path in the caller-owned workspace.
        maximum_output: Finite output byte limit.
    """
    import importlib.resources
    import io

    import pikepdf

    class BoundedBuffer(io.BytesIO):
        """Bound the in-memory compatibility-stamping output."""
        def write(self, data):
            """Reject a metadata-stamping write beyond the configured output byte limit.

            Args:
                data: Bytes requested by the PDF writer.

            Returns:
                Number of bytes accepted by the underlying file or memory buffer.

            Raises:
                ValueError: The write would exceed the configured output byte limit.
            """
            if self.tell() + len(data) > maximum_output:
                raise ValueError("OUTPUT_LIMIT")
            return super().write(data)

    try:
        with pikepdf.open(output) as pdf:
            profile = pdf.make_stream(
                importlib.resources.files("ocrmypdf.data")
                .joinpath("sRGB.icc")
                .read_bytes()
            )
            profile["/N"] = 3
            pdf.Root["/OutputIntents"] = pikepdf.Array(
                [
                    pdf.make_indirect(
                        pikepdf.Dictionary(
                            Type=pikepdf.Name("/OutputIntent"),
                            S=pikepdf.Name("/GTS_PDFA1"),
                            OutputConditionIdentifier=pikepdf.String("sRGB"),
                            DestOutputProfile=profile,
                        )
                    )
                ]
            )
            with pdf.open_metadata(set_pikepdf_as_editor=False) as metadata:
                metadata["pdfaid:part"] = "2"
                metadata["pdfaid:conformance"] = "B"
            buffer = BoundedBuffer()
            pdf.save(buffer)
        Path(output).write_bytes(buffer.getvalue())
    except (
        ImportError,
        OSError,
        ValueError,
        RuntimeError,
        TypeError,
        KeyError,
        AttributeError,
        SyntaxError,
    ):
        return


if __name__ == "__main__":
    try:
        result = prepare(sys.argv[1:])
    except Exception:
        result = 5
    if result:
        print("IMAGE_PREPARATION_FAILED", flush=True)
    sys.exit(result)
