"""Extract source text, PDF metadata or bounded mail composition evidence.

The helper writes private JSON/HTML/inline-resource files for the .NET document
pipeline. It performs no OCR and initiates no network fetch. The caller supplies
input/output limits and owns cancellation, cleanup and durable publication.
"""

import codecs
import html
import json
import re
import sys
from pathlib import Path
from zoneinfo import ZoneInfo


def metadata_entry(key, value, prefix="", namespace=""):
    """Build one namespace/prefix/key/value metadata entry for the shared extraction shape.

    Args:
        key: Metadata key from the source.
        value: Candidate value to normalize or validate.
        prefix: Metadata namespace prefix, when known.
        namespace: Metadata namespace URI, when known.

    Returns:
        Structured string metadata entry.
    """
    return {"namespace": namespace, "prefix": prefix, "key": key, "value": value}


def read_text(raw):
    """Decode BOM-aware source text with replacement fallback and remove NULs while preserving whitespace.

    Args:
        raw: Original encoded source-text bytes.

    Returns:
        Decoded source text with original whitespace preserved and NULs removed.
    """
    encoding = (
        "utf-16"
        if raw.startswith((codecs.BOM_UTF16_LE, codecs.BOM_UTF16_BE))
        else "utf-8-sig"
        if raw.startswith(codecs.BOM_UTF8)
        else "utf-8"
    )
    try:
        text = raw.decode(encoding)
    except UnicodeDecodeError:
        text = raw.decode("utf-8", errors="replace")
    return text.replace("\x00", "")


def inspect_pdf(source):
    """Read page count, tagged status and XMP metadata while rejecting encrypted PDFs.

    Args:
        source: Original private input path.

    Returns:
        Page count, metadata list and tagged-PDF flag.
    """
    import pikepdf

    result = []
    with pikepdf.open(source) as pdf:
        if pdf.is_encrypted:
            raise ValueError("ENCRYPTED")
        count = len(pdf.pages)
        tagged = bool(pdf.Root.get("/MarkInfo", {}).get("/Marked", False))
        with pdf.open_metadata(set_pikepdf_as_editor=False) as metadata:
            for name, value in metadata.items():
                match = re.fullmatch(r"\{(.*)\}(.*)", name)
                if match:
                    namespace, key = match.groups()
                    value = (
                        " ".join(str(item) for item in value)
                        if isinstance(value, list)
                        else str(value)
                    )
                    result.append(
                        metadata_entry(
                            key,
                            value,
                            metadata.REVERSE_NS.get(namespace, ""),
                            namespace,
                        )
                    )
    return {"pages": count, "metadata": result, "tagged": tagged}


def safe_mail_html(content, resources):
    """Remove active/external HTML references and substitute only known inline content-ID resources.

    The parser has network access disabled. The returned sanitized rendition is
    separate from the original HTML string retained for text extraction.

    Args:
        content: Source HTML to sanitize without network access.
        resources: Known content-ID to private-resource-name mapping.

    Returns:
        Sanitized HTML with only supplied inline-resource references.
    """
    from lxml import html as html_parser

    tree = html_parser.fromstring(
        content, parser=html_parser.HTMLParser(no_network=True)
    )
    for element in list(tree.iter()):
        if not isinstance(element.tag, str):
            continue
        if element.tag.lower() in {
            "script",
            "style",
            "link",
            "base",
            "iframe",
            "object",
            "embed",
            "form",
            "svg",
            "math",
        }:
            if element.getparent() is not None:
                element.drop_tree()
            else:
                element.clear()
            continue
        for name in list(element.attrib):
            value = element.attrib[name]
            if name.lower() == "src" and value in resources:
                element.attrib[name] = resources[value]
            elif name.lower() not in {
                "alt",
                "title",
                "width",
                "height",
                "colspan",
                "rowspan",
                "align",
            }:
                del element.attrib[name]
    return html_parser.tostring(tree, encoding="unicode")


def extract_mail(source, directory, time_zone):
    """Extract mail headers, normalized body text, dates and inline-resource composition files.

    Uses the supplied time zone for naive dates and writes resources under generated
    private names; it does not recognize attachment text or fetch remote content.

    Args:
        source: Original private input path.
        directory: Caller-owned private workspace.
        time_zone: Configured source date interpretation time zone.

    Returns:
        Text, date, metadata and generated resource-name evidence.
    """
    from humanize import naturalsize
    from imap_tools import MailMessage

    mail = MailMessage.from_bytes(source.read_bytes())
    if mail.from_values is None:
        raise ValueError("MAIL_FROM")
    date = mail.date
    if date.tzinfo is None:
        date = date.replace(tzinfo=ZoneInfo(time_zone))

    def normalize(value):
        """Collapse whitespace only for the composed plain-text mail body.

        Args:
            value: Plain-text mail-body fragment to normalize.

        Returns:
            Text with whitespace runs collapsed and boundary whitespace removed.
        """
        return re.sub(r"\s+", " ", value).strip()

    prefix = f"Subject: {mail.subject}\n\nFrom: {mail.from_values.full}\n\nTo: {', '.join(item.full for item in mail.to_values)}\n\n"
    for label, values in (("CC", mail.cc_values), ("BCC", mail.bcc_values)):
        if values:
            prefix += f"{label}: {', '.join(item.full for item in values)}\n\n"
    if mail.attachments:
        prefix += (
            "Attachments: "
            + ", ".join(
                f"{item.filename} ({naturalsize(item.size, binary=True, format='%.2f')})"
                for item in mail.attachments
            )
            + "\n\n"
        )
    metadata = [
        metadata_entry(key, ", ".join(values), "header")
        for key, values in mail.headers.items()
    ]
    metadata.extend(
        [
            metadata_entry(
                "attachments",
                ", ".join(
                    f"{item.filename}({naturalsize(item.size, binary=True, format='%.2f')})"
                    for item in mail.attachments
                ),
            ),
            metadata_entry("date", date.strftime("%Y-%m-%d %H:%M:%S %Z")),
        ]
    )
    metadata.sort(key=lambda item: (item["prefix"], item["key"]))
    resources = {}
    names = []
    for index, attachment in enumerate(mail.attachments):
        if not attachment.content_id:
            continue
        name = f"inline-resource-{index}"
        with (directory / name).open("xb") as output:
            output.write(attachment.payload)
        resources[f"cid:{attachment.content_id}"] = name
        names.append(name)
    body = normalize(mail.text)
    headers_html = (
        "<!doctype html><meta charset='utf-8'><pre>"
        + html.escape(
            prefix
            + "Date: "
            + date.astimezone(ZoneInfo(time_zone)).strftime("%Y-%m-%d %H:%M")
            + "\n\n"
            + mail.text.strip()
        )
        + "</pre>"
    )
    (directory / "headers.html").write_text(headers_html, encoding="utf-8")
    if mail.html:
        (directory / "body.html").write_text(
            safe_mail_html(mail.html, resources), encoding="utf-8"
        )
    return {
        "text_prefix": prefix,
        "plain_text": body,
        "html_content": mail.html,
        "date": date.isoformat(),
        "metadata": metadata,
        "resources": names,
    }


def process(arguments):
    """Dispatch the fixed helper operation and write bounded UTF-8 JSON using exclusive creation.

    Args:
        arguments: Fixed CLI arguments supplied by the .NET utility adapter.

    Returns:
        Zero on exclusive report creation; unsupported or capacity exit code for checked rejection.
    """
    operation, source, output, media, maximum, time_zone = arguments
    source, output = Path(source), Path(output)
    if operation == "pdf":
        result = inspect_pdf(source)
    elif operation == "extract" and media in {
        "text/plain",
        "text/csv",
        "application/csv",
        "text/markdown",
    }:
        result = {"text": read_text(source.read_bytes()), "metadata": [], "date": None}
    elif operation == "extract" and media == "message/rfc822":
        result = extract_mail(source, output.parent, time_zone)
    else:
        return 3
    encoded = json.dumps(result, ensure_ascii=False, allow_nan=False).encode("utf-8")
    if not 0 < len(encoded) <= int(maximum):
        return 4
    with output.open("xb") as target:
        target.write(encoded)
    return 0


if __name__ == "__main__":
    try:
        result = process(sys.argv[1:])
    except ImportError:
        result = 6
    except (OSError, ValueError, TypeError, KeyError, OverflowError):
        result = 2
    except Exception:
        result = 5
    if result:
        sys.stdout.write("DOCUMENT_PROCESSING_FAILED\n")
    sys.exit(result)
