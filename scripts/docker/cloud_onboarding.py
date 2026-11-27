import fcntl
import getpass
import hashlib
import json
import os
import re
import shutil
import stat
import tempfile
import warnings
from contextlib import contextmanager
from pathlib import Path

SHARED_IMAGE_TAG = "ocr/ocr-service:local"


def setup_cloud(dev, source=None):
    dev.setup()
    dev.STATE.joinpath("build").mkdir(exist_ok=True, mode=0o700)
    settings = (
        Path(source).expanduser()
        if source
        else dev.CLOUD_CONFIG / "azure-settings.json"
    )
    if not (dev.STATE / "azure.env").exists():
        if not settings.exists():
            endpoint = input("Azure Document Intelligence HTTPS endpoint: ").strip()
            tier = input("Pricing tier [F0]: ").strip() or "F0"
            from urllib.parse import urlsplit

            host = urlsplit(endpoint).hostname
            if not host or tier not in {"F0", "S0"}:
                raise RuntimeError("Invalid endpoint or tier; no key requested")
            dev.CLOUD_CONFIG.mkdir(parents=True, exist_ok=True, mode=0o700)
            key = dev.CLOUD_CONFIG / "api-key"
            if not key.exists():
                with warnings.catch_warnings():
                    warnings.simplefilter("error", getpass.GetPassWarning)
                    try:
                        value = getpass.getpass("Azure API key (hidden): ").strip()
                    except getpass.GetPassWarning:
                        raise RuntimeError(
                            "A secure terminal is required for hidden API-key entry"
                        ) from None
                if not value or any(c.isspace() for c in value):
                    raise RuntimeError(
                        "API key must be nonempty and contain no whitespace"
                    )
                private_write(key, value)
                del value
            private_write(
                settings,
                json.dumps(
                    {
                        "endpoint": endpoint,
                        "resource_alias": host.split(".")[0],
                        "key_file": str(key),
                        "pricing_tier": tier,
                    }
                )
                + "\n",
            )
        configure(dev, settings)
    else:
        dev.check()
        print(
            "Existing Azure credentials and configuration preserved; no input requested."
        )
    print(
        "Azure credentials configured in shared OCR state; provider remains unchanged. "
        "After the Local build, use prepare-cloud.sh to prepare and synchronize optional capability. "
        "Preparation requires paused submissions; local commands retain the same infrastructure."
    )


def private_write(path, content):
    with open(
        path, "x", opener=lambda name, flags: os.open(name, flags, 0o600)
    ) as target:
        target.write(content)


MEASUREMENT_FIELDS = {
    "AzureDocumentIntelligence": {
        "Endpoint",
        "ResourceAlias",
        "AuthenticationMode",
        "ModelId",
        "ApiVersion",
        "SubmissionTimeoutSeconds",
        "RequestTimeoutSeconds",
        "MaximumExecutionSeconds",
    },
    "DocumentProcessing": {
        "MaximumInputBytes",
        "MaximumTextBytes",
        "MaximumPdfBytes",
        "MaximumPages",
        "MaximumDecodedPixels",
        "RasterDpi",
        "ContractsRoot",
        "ScratchRoot",
        "PythonExecutable",
        "ProcessSessionExecutable",
        "PdfValidationExecutable",
        "PdfTextExecutable",
        "PdfRasterExecutable",
        "ExtractionScript",
        "ImagePreparationScript",
        "PdfAssemblyScript",
        "PdfAValidatorExecutable",
        "TikaEndpoint",
        "GotenbergEndpoint",
    },
    "CloudExecution": {
        "PricingTier",
        "MaximumSubmissionAttempts",
        "MaximumStatusCalls",
        "MaximumReadFailures",
        "MaximumJsonBytes",
        "PollIntervalSeconds",
        "InitialBackoffSeconds",
        "MaximumBackoffSeconds",
        "ReservationBytes",
        "SubmissionPaused",
        "CredentialRevision",
        "MaximumInFlightOperations",
        "SubmissionIntervalSeconds",
        "ReadIntervalSeconds",
    },
}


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
    image = image or getattr(dev, "RESOURCE_PROJECT", getattr(dev, "PROJECT", "ocr")) + "/ocr-service:local"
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


def measurement_configuration(dev):
    azure = dev.STATE / "azure.env"
    if not azure.is_file():
        raise RuntimeError("azure.env missing; run setup-cloud.sh first")
    validate_private(dev, azure)
    values = {}
    for path in [dev.STATE / "ocr.env", azure]:
        if path.exists():
            validate_private(dev, path)
            values.update(dev.example(path))
    return filter_measurement_configuration(values)


def filter_measurement_configuration(values):
    result = {}
    for name, value in values.items():
        section, separator, field = name.partition("__")
        if separator and (
            field in MEASUREMENT_FIELDS.get(section, set())
            or section == "AzureDocumentIntelligence"
            and re.fullmatch(r"AllowedEndpointHosts__\d+", field)
        ):
            result[name] = str(value).lower() if isinstance(value, bool) else str(value)
    result["AzureDocumentIntelligence__ApiKeyFile"] = "/offline/no-credential"
    return result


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
                    "Missing measured cloud manifest; run prepare-cloud.sh"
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


def run_offline_measurement(dev, image_id, output, configuration):
    arguments = [
        "docker",
        "run",
        "--rm",
        "--network",
        "none",
        "--user",
        "1654:1654",
        "--read-only",
        "--cap-drop",
        "ALL",
        "--security-opt",
        "no-new-privileges:true",
        "--tmpfs",
        "/tmp:rw,noexec,nosuid,nodev,size=64m",
        "--entrypoint",
        "dotnet",
        "--volume",
        f"{output}:/cloud-output:rw",
    ]
    for name, value in sorted(configuration.items()):
        arguments += ["--env", name + "=" + value]
    dev.docker(
        *arguments,
        image_id,
        "OcrService.Api.dll",
        "--cloud-manifest-output",
        "/cloud-output/cloud-manifest.json",
        show=True,
        operation="offline cloud manifest measurement",
    )


def enable_cloud_capability(dev):
    import provider_selection

    provider_selection.select_provider(dev, None, enable_cloud=True)


def prepare_cloud(dev, *, refresh=False):
    dev.check()
    with preparation_lock(dev) as build:
        retained = accepted_policy(dev, required=False)
        image_id = resolve_image_id(dev)
        configuration = measurement_configuration(dev)
        if configuration.get("CloudExecution__SubmissionPaused", "").lower() != "true":
            raise RuntimeError("Pause new Azure submissions before cloud policy preparation")
        if refresh and retained is not None:
            import provider_selection

            provider_selection.verify_policy_refresh(dev)
        candidate = Path(tempfile.mkdtemp(prefix=".cloud-candidate-", dir=build))
        try:
            output = candidate / "output"
            output.mkdir(mode=0o700)
            dev.grant(output, 1654, "rwx")
            run_offline_measurement(dev, image_id, output, configuration)
            generated = output / "cloud-manifest.json"
            if (
                generated.is_symlink()
                or not generated.is_file()
                or generated.stat().st_uid not in {os.getuid(), 1654}
            ):
                raise RuntimeError("Cloud manifest generation produced no valid output")
            content = generated.read_bytes()
            validate_manifest(content)
            digest = hashlib.sha256(content).hexdigest()
            if retained is not None and not refresh:
                if (retained / "cloud-manifest.json").read_bytes() != content:
                    raise RuntimeError(
                        "Measured cloud policy changed; retained manifest preserved, use explicit refresh"
                    )
                if (
                    dev.example(retained / "cloud-image.env")["SD6_CLOUD_IMAGE"]
                    != image_id
                ):
                    raise RuntimeError(
                        "Measured image differs from retained binding; explicit refresh required"
                    )
            else:
                policies = build / "cloud-policies"
                policies.mkdir(exist_ok=True, mode=0o700)
                validate_private(dev, policies, directory=True)
                destination = policies / (
                    digest + "-" + image_id.removeprefix("sha256:")
                )
                bundle = candidate / "accepted"
                bundle.mkdir(mode=0o700)
                for name, value in {
                    "cloud-manifest.json": content,
                    "cloud-pins.env": f"SD6_CLOUD_MANIFEST_SHA256='{digest}'\n".encode(),
                    "cloud-image.env": f"SD6_CLOUD_IMAGE='{image_id}'\n".encode(),
                }.items():
                    atomic_write(bundle / name, value)
                dev.grant(bundle / "cloud-manifest.json", 1654, "r")
                if destination.exists():
                    validate_private(dev, destination, directory=True)
                    for name in [
                        "cloud-manifest.json",
                        "cloud-pins.env",
                        "cloud-image.env",
                    ]:
                        validate_private(
                            dev,
                            destination / name,
                            transport="r--" if name.endswith(".json") else None,
                        )
                        if (destination / name).read_bytes() != (
                            bundle / name
                        ).read_bytes():
                            raise RuntimeError(
                                "Retained policy directory has conflicting content"
                            )
                else:
                    os.rename(bundle, destination)
                atomic_write(
                    build / "cloud-current.env",
                    f"SD6_CLOUD_POLICY_DIR='{destination}'\n"
                    f"SD6_CLOUD_MANIFEST_SHA256='{digest}'\nSD6_CLOUD_IMAGE='{image_id}'\n",
                )
        finally:
            shutil.rmtree(candidate)
    enable_cloud_capability(dev)
    print(
        "Offline cloud policy verified and capability synchronized through the guarded provider transition. "
        "Deployment default unchanged; submissions remain paused. No Azure request."
    )


def configure(dev, source):
    dev.check()
    settings = json.loads(Path(source).read_text())
    if set(settings) != {"endpoint", "resource_alias", "key_file", "pricing_tier"}:
        raise RuntimeError(
            "Azure settings require endpoint, resource_alias, key_file and pricing_tier only"
        )
    from urllib.parse import urlsplit

    endpoint = urlsplit(settings["endpoint"])
    if (
        endpoint.scheme != "https"
        or not endpoint.hostname
        or endpoint.port not in {None, 443}
        or endpoint.username
        or endpoint.password
        or endpoint.path not in {"", "/"}
        or endpoint.query
        or endpoint.fragment
        or settings["pricing_tier"] not in {"F0", "S0"}
    ):
        raise RuntimeError("Invalid Azure endpoint or tier")
    key = Path(settings["key_file"])
    if (
        not key.is_absolute()
        or key.is_symlink()
        or not key.is_file()
        or key.stat().st_uid != os.getuid()
        or key.resolve().is_relative_to(dev.REPO)
        or key.stat().st_mode & 0o007
    ):
        raise RuntimeError(
            "Provide an existing owner-only key file outside the checkout; no key values"
        )
    if (dev.STATE / "azure.env").exists():
        raise RuntimeError(
            "Existing Azure configuration retained; review it without automatic replacement"
        )
    granted = False
    if key.stat().st_mode & 0o070:
        acl = dev.run(["getfacl", "-cp", "--numeric", str(key)]).decode().splitlines()
        allowed = {
            "user::rw-",
            "user::r--",
            "user:1654:r--",
            "group::---",
            "mask::r--",
            "other::---",
            "",
        }
        if not {"user:1654:r--", "group::---", "other::---"}.issubset(acl) or any(
            line not in allowed for line in acl
        ):
            raise RuntimeError(
                "Azure key has unapproved group/named-user permissions; existing key preserved"
            )
        granted = True
    if not granted:
        dev.grant(key, 1654, "r")
    values = {
        "SD6_AZURE_KEY_FILE": key,
        "Ocr__Provider": "azure-document-intelligence",
        "AzureDocumentIntelligence__Endpoint": settings["endpoint"].rstrip("/") + "/",
        "AzureDocumentIntelligence__AllowedEndpointHosts__0": endpoint.hostname,
        "AzureDocumentIntelligence__ResourceAlias": settings["resource_alias"],
        "AzureDocumentIntelligence__SubmissionTimeoutSeconds": 15,
        "AzureDocumentIntelligence__RequestTimeoutSeconds": 15,
        "AzureDocumentIntelligence__MaximumExecutionSeconds": 120,
        "AzureDocumentIntelligence__ApiKeyFile": "/run/ocr-signing/azure-api-key",
        "CloudExecution__PricingTier": settings["pricing_tier"],
        "CloudExecution__SubmissionPaused": "true",
        "CloudExecution__ReservationBytes": 67108864,
        "CheckpointStorage__MaximumRetainedBytes": 1073741824,
        "CheckpointStorage__MaximumBytesPerExecution": 67108864,
        "CheckpointStorage__MaximumPayloadBytes": 20971520,
        "CheckpointStorage__TerminalRetentionSeconds": 86400,
        "DocumentProcessing__MaximumInputBytes": 20971520,
        "DocumentProcessing__MaximumTextBytes": 2097152,
        "DocumentProcessing__ContractsRoot": "/app/contracts",
        "DocumentProcessing__MaximumDecodedPixels": 25000000,
        "DocumentProcessing__ExtractionScript": "/app/Engines/process_multiformat.py",
        "DocumentProcessing__ImagePreparationScript": "/app/Engines/prepare_multiformat.py",
        "DocumentProcessing__PdfAssemblyScript": "/app/cloud_pdf.py",
        "DocumentProcessing__TikaEndpoint": "https://ocr-converters:8443/tika/",
        "DocumentProcessing__GotenbergEndpoint": "https://ocr-converters:8443/gotenberg/",
    }
    dev.env_file("azure.env", values)
    print(
        "Azure configured with submission paused. No resource, request or stack action performed."
    )


def measure(dev):
    prepare_cloud(dev)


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
            "Missing or mismatched measured cloud manifest; run prepare-cloud.sh"
        )
    saved = dev.example(directory / "cloud-image.env")["SD6_CLOUD_IMAGE"]
    if resolve_image_id(dev, config["services"]["ocr-service"]["image"]) != saved:
        raise RuntimeError(
            "Cloud runtime immutable image differs from accepted image binding; explicit refresh required"
        )


def submissions(dev, config, paused):
    dev.check()
    if not paused:
        dev.measured_pin(config)
        if dev.selected_provider() != "azure-document-intelligence":
            raise RuntimeError("Azure selection required for new submissions")
    path = dev.STATE / "azure.env"
    validate_private(dev, path)
    content, count = re.subn(
        r"(?m)^CloudExecution__SubmissionPaused=.*$",
        "CloudExecution__SubmissionPaused='" + str(paused).lower() + "'",
        path.read_text(),
    )
    if count != 1:
        raise RuntimeError(
            "Missing or ambiguous submission gate; configuration preserved"
        )
    atomic_write(path, content)
    if dev.cloud_recovery_enabled():
        dev.claim()
        running = dev.docker(*dev.compose("ps", "-q", "ocr-service")).strip()
        if running:
            dev.docker(
                *dev.compose(
                    "up",
                    "-d",
                    "--no-deps",
                    "--force-recreate",
                    "--no-build",
                    "--pull",
                    "never",
                    "--wait",
                    "ocr-service",
                ),
                show=True,
            )
    print(
        "New Azure submissions paused; saved-operation recovery remains configured."
        if paused
        else "New Azure submissions explicitly enabled for authorized synthetic work; pause afterward."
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
