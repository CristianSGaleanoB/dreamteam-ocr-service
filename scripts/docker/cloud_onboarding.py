import fcntl
import hashlib
import json
import os
import re
import stat
import tempfile
from contextlib import contextmanager
from pathlib import Path

SHARED_IMAGE_TAG = "ocr/ocr-service:local"


def validate_private(
    dev, path, *, directory=False, transport=None, require_transport=False
):
    info = path.lstat()
    expected = stat.S_ISDIR if directory else stat.S_ISREG
    if not expected(info.st_mode) or info.st_uid != os.getuid():
        raise RuntimeError(
            "Private artifact ownership/type invalid; symlinks are forbidden"
        )
    if info.st_mode & 0o007:
        raise RuntimeError("Private artifact permits unauthorized other-user access")
    lines = dev.run(["getfacl", "-cp", "--numeric", str(path)]).decode().splitlines()
    entries = {line.split()[0] for line in lines if line.strip()}
    owner = "user::rwx" if directory else "user::rw-"
    allowed = {owner, "group::---", "other::---"}
    if not directory:
        allowed.add("user::r--")
    if transport:
        allowed |= {"user:1654:" + transport, "mask::" + transport}
    if not {"group::---", "other::---"}.issubset(entries) or not entries.issubset(
        allowed
    ):
        raise RuntimeError(
            "Private artifact permissions contain unauthorized group/named-user access"
        )
    if (
        require_transport
        and os.getuid() != 1654
        and "user:1654:" + transport not in entries
    ):
        raise RuntimeError("Accepted manifest lacks the authorized worker read grant")


@contextmanager
def preparation_lock(dev):
    build = dev.STATE / "build"
    build.mkdir(exist_ok=True, mode=0o700)
    validate_private(dev, build, directory=True, transport="rwx")
    path = build / ".cloud-preparation.lock"
    descriptor = os.open(path, os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    try:
        validate_private(dev, path)
        fcntl.flock(descriptor, fcntl.LOCK_EX)
        yield build
    finally:
        os.close(descriptor)


def resolve_image_id(dev, image=None):
    image = (
        image
        or getattr(dev, "RESOURCE_PROJECT", getattr(dev, "PROJECT", "ocr"))
        + "/ocr-service:local"
    )
    try:
        identifier = (
            dev.docker("docker", "image", "inspect", "--format", "{{.Id}}", image)
            .decode()
            .strip()
        )
    except RuntimeError as error:
        raise RuntimeError(
            "Configured shared image unavailable; run build.sh first"
        ) from error
    if not re.fullmatch(r"sha256:[a-f0-9]{64}", identifier):
        raise RuntimeError(
            "Cannot resolve immutable image ID for configured shared runtime"
        )
    return identifier


def validate_manifest(content):
    try:
        value = json.loads(content)
        if (
            set(value)
            != {
                "revision",
                "provider",
                "api_version",
                "model_id",
                "resource_alias",
                "endpoint",
                "configuration_digest",
                "catalog_digest",
                "assemblies",
                "files",
            }
            or len(content) > 1_048_576
            or value["revision"] != 1
            or value["provider"] != "azure-document-intelligence"
            or value["api_version"] != "2024-11-30"
            or value["model_id"] != "prebuilt-read"
            or not value["resource_alias"]
            or not value["endpoint"].startswith("https://")
        ):
            raise ValueError()
        for name in ["configuration_digest", "catalog_digest"]:
            if not re.fullmatch("[a-f0-9]{64}", value[name]):
                raise ValueError()
        for name in ["assemblies", "files"]:
            if not value[name] or not all(
                re.fullmatch("[a-f0-9]{64}", digest) for digest in value[name].values()
            ):
                raise ValueError()
    except (ValueError, KeyError, TypeError, AttributeError):
        raise RuntimeError(
            "Invalid measured cloud manifest; accepted state preserved"
        ) from None
    return value


def accepted_policy(dev, *, required=True):
    build = dev.STATE / "build"
    pointer = build / "cloud-current.env"
    if pointer.exists() or pointer.is_symlink():
        validate_private(dev, pointer)
        values = dev.example(pointer)
        directory = Path(values.get("SD6_CLOUD_POLICY_DIR", ""))
        if (
            set(values)
            != {"SD6_CLOUD_POLICY_DIR", "SD6_CLOUD_MANIFEST_SHA256", "SD6_CLOUD_IMAGE"}
            or not directory.is_absolute()
            or directory.parent != build / "cloud-policies"
            or not re.fullmatch(r"[a-f0-9]{64}-[a-f0-9]{64}", directory.name)
        ):
            raise RuntimeError("Invalid cloud policy directory binding")
        for parent in [build / "cloud-policies", directory]:
            validate_private(dev, parent, directory=True)
    else:
        directory = build
        names = [
            directory / name
            for name in ["cloud-manifest.json", "cloud-pins.env", "cloud-image.env"]
        ]
        if not any(p.exists() or p.is_symlink() for p in names):
            if required:
                raise RuntimeError(
                    "Missing retained deployment cloud manifest; preserve state for reviewed recovery"
                )
            return None
        if not all(p.is_file() and not p.is_symlink() for p in names):
            raise RuntimeError(
                "Incomplete partial cloud policy artifacts; retained state requires review"
            )
        values = {}
    for name in ["cloud-manifest.json", "cloud-pins.env", "cloud-image.env"]:
        path = directory / name
        if not path.exists():
            raise RuntimeError(
                "Incomplete partial cloud policy artifacts; retained state requires review"
            )
        validate_private(
            dev,
            path,
            transport="r--" if name.endswith(".json") else None,
            require_transport=name.endswith(".json"),
        )
    content = (directory / "cloud-manifest.json").read_bytes()
    validate_manifest(content)
    digest = hashlib.sha256(content).hexdigest()
    pins = dev.example(directory / "cloud-pins.env")
    image = dev.example(directory / "cloud-image.env").get("SD6_CLOUD_IMAGE", "")
    if (
        set(pins) != {"SD6_CLOUD_MANIFEST_SHA256"}
        or pins.get("SD6_CLOUD_MANIFEST_SHA256") != digest
        or not re.fullmatch(r"sha256:[a-f0-9]{64}", image)
    ):
        raise RuntimeError("Retained cloud digest/image binding is invalid")
    if values and (
        values.get("SD6_CLOUD_MANIFEST_SHA256") != digest
        or values.get("SD6_CLOUD_IMAGE") != image
    ):
        raise RuntimeError(
            "Cloud policy pointer differs from retained digest/image binding"
        )
    return directory


def atomic_write(path, content):
    descriptor, name = tempfile.mkstemp(prefix="." + path.name + "-", dir=path.parent)
    try:
        with os.fdopen(descriptor, "wb") as target:
            target.write(content.encode() if isinstance(content, str) else content)
            target.flush()
            os.fsync(target.fileno())
        os.replace(name, path)
        directory = os.open(path.parent, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(directory)
        finally:
            os.close(directory)
    finally:
        Path(name).unlink(missing_ok=True)


def measured_pin(dev, config):
    directory = accepted_policy(dev)
    pin = config["services"]["ocr-service"]["environment"].get(
        "Ocr__PolicyManifestSha256", ""
    )
    if (
        hashlib.sha256((directory / "cloud-manifest.json").read_bytes()).hexdigest()
        != pin
    ):
        raise RuntimeError(
            "Missing or mismatched retained cloud manifest; preserve state for reviewed recovery"
        )
    saved = dev.example(directory / "cloud-image.env")["SD6_CLOUD_IMAGE"]
    if resolve_image_id(dev, config["services"]["ocr-service"]["image"]) != saved:
        raise RuntimeError(
            "Cloud runtime immutable image differs from accepted image binding; explicit refresh required"
        )


def validate_runtime(dev):
    probe = """
import socket, ssl, urllib.request
from pathlib import Path
context = ssl.create_default_context(cafile='/run/ocr-public/ca.pem')
password = Path('/run/ocr-worker/broker-password').read_bytes().strip()
def command(stream, *parts):
    values = [p if isinstance(p, bytes) else p.encode() for p in parts]
    stream.write(b'*' + str(len(values)).encode() + b'\\r\\n' + b''.join(
        b'$' + str(len(p)).encode() + b'\\r\\n' + p + b'\\r\\n' for p in values))
    stream.flush()
    return stream.readline().strip()
with socket.create_connection(('g5-broker', 6379), timeout=8) as raw:
    with context.wrap_socket(raw, server_hostname='g5-broker') as tls:
        with tls.makefile('rwb') as stream:
            assert command(stream, 'AUTH', 'ocr_worker', password) == b'+OK'
            assert command(stream, 'PING') == b'+PONG'
assert urllib.request.urlopen('https://ocr-converters:8443/health', context=context, timeout=10).status == 200
for path in ['/usr/bin/qpdf', '/usr/bin/pdftoppm', '/usr/bin/pdftotext', '/usr/local/bin/ocr-verapdf']:
    assert Path(path).is_file()
"""
    dev.docker(
        *dev.compose(
            "exec",
            "-T",
            "ocr-service",
            "/opt/document/bin/python",
            "-I",
            "-B",
            "-c",
            probe,
        )
    )
    tables = dev.docker(
        *dev.compose(
            "exec",
            "-T",
            "ocr-db",
            "psql",
            "-U",
            "ocr_admin",
            "-d",
            "ocr",
            "-Atc",
            "SELECT count(*) FROM information_schema.tables WHERE table_schema='ocr_service' AND table_name IN "
            "('jobs','outbox','event_identities','provider_executions','provider_payloads','checkpoint_capacity','provider_rate');",
        )
    )
    if tables.strip() != b"7":
        raise RuntimeError("Cloud database migrations are incomplete")
    print(
        "PASS: cloud migrations, worker-role TLS broker connectivity, TLS converters and preparation tools; no Azure request."
    )
