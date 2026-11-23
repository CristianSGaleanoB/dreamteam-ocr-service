import json
import math
import runpy
import sys
import warnings
from pathlib import Path


def prepare(arguments):
    import img2pdf
    import pillow_heif
    from PIL import Image
    from PIL import ImageFile
    from PIL import ImageOps

    (
        source,
        output,
        media,
        pixel_limit,
        frame_limit,
        output_limit,
        requested_dpi,
        mode,
    ) = arguments
    formats = {
        "image/jpeg": "JPEG",
        "image/png": "PNG",
        "image/tiff": "TIFF",
        "image/bmp": "BMP",
        "image/gif": "GIF",
        "image/webp": "WEBP",
        "image/heic": "HEIF",
    }
    if media not in formats or mode not in {"ocr", "off"}:
        return 3
    maximum_pixels, maximum_frames, maximum_output = (
        int(pixel_limit),
        int(frame_limit),
        int(output_limit),
    )
    if min(maximum_pixels, maximum_frames, maximum_output) <= 0:
        return 4
    pillow_heif.register_heif_opener()
    Image.MAX_IMAGE_PIXELS = maximum_pixels
    ImageFile.LOAD_TRUNCATED_IMAGES = False
    warnings.simplefilter("error", Image.DecompressionBombWarning)
    with Image.open(source) as image:
        if image.format != formats[media]:
            return 2
        frames = getattr(image, "n_frames", 1)
        if not 1 <= frames <= maximum_frames:
            return 4
        total_pixels = 0
        for index in range(frames):
            image.seek(index)
            total_pixels += image.width * image.height
            if image.width <= 0 or image.height <= 0 or total_pixels > maximum_pixels:
                return 4
    if media == "image/jpeg":
        previous = runpy.run_path(str(Path(__file__).with_name("prepare_image.py")))
        result = previous["prepare"](arguments)
        if result:
            return result
    else:
        paths = []
        with Image.open(source) as image:
            for index in range(frames):
                image.seek(index)
                image.load()
                frame = ImageOps.exif_transpose(image.copy())
                if frame.mode in {"RGBA", "P"}:
                    frame = frame.convert("RGB")
                elif frame.mode == "LA":
                    frame = frame.convert("L")
                embedded = image.info.get("dpi", (None, None))[0]
                dpi = (
                    round(embedded)
                    if embedded and math.isfinite(embedded) and embedded >= 10
                    else None
                )
                requested = int(requested_dpi) if requested_dpi else None
                if mode == "off":
                    dpi = requested if requested and requested >= 10 else dpi
                else:
                    dpi = dpi or (requested if requested and requested >= 10 else None)
                dpi = dpi or max(10, int(frame.width / (21 / 2.54)))
                path = Path(output).with_name(f"frame-{index}.tiff")
                frame.save(path, format="TIFF", dpi=(dpi, dpi))
                paths.append(str(path))
        with Path(output).open("xb") as target:

            class BoundedOutput:
                def write(self, data):
                    if target.tell() + len(data) > maximum_output:
                        raise ValueError("OUTPUT_LIMIT")
                    return target.write(data)

                def tell(self):
                    return target.tell()

            img2pdf.convert(
                *paths, outputstream=BoundedOutput(), engine=img2pdf.Engine.internal
            )
        if mode == "off":
            previous = runpy.run_path(str(Path(__file__).with_name("prepare_image.py")))
            previous["stamp_pdfa"](output, maximum_output)
    Path(output + ".json").write_text(
        json.dumps({"frames": frames, "metadata": []}), encoding="utf-8"
    )
    return 0


if __name__ == "__main__":
    try:
        from PIL import Image

        result = prepare(sys.argv[1:])
    except ImportError:
        result = 6
    except (Image.DecompressionBombError, Image.DecompressionBombWarning):
        result = 4
    except (OSError, ValueError, TypeError, KeyError, OverflowError, SyntaxError):
        result = 2
    except Exception:
        result = 5
    if result:
        sys.stdout.write("IMAGE_PREPARATION_FAILED\n")
    sys.exit(result)
