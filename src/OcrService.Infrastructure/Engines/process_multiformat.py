import codecs
import html
import json
import re
import sys
from pathlib import Path
from zoneinfo import ZoneInfo


def metadata_entry(key, value, prefix="", namespace=""):
    return {"namespace": namespace, "prefix": prefix, "key": key, "value": value}


def read_text(raw):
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
    from humanize import naturalsize
    from imap_tools import MailMessage

    mail = MailMessage.from_bytes(source.read_bytes())
    if mail.from_values is None:
        raise ValueError("MAIL_FROM")
    date = mail.date
    if date.tzinfo is None:
        date = date.replace(tzinfo=ZoneInfo(time_zone))

    def normalize(value):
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
