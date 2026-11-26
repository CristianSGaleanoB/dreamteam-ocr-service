import hashlib
import getpass
import ipaddress
import json
import os
from pathlib import Path
import re
import socket
import tempfile
import warnings


def setup_cloud(dev, source=None):
    if dev.STATE == dev.state_root / ("ocr-" + dev.identity):
        raise RuntimeError("Cloud setup requires separate state; local state is preserved")
    dev.setup()
    dev.STATE.joinpath("build").mkdir(exist_ok=True, mode=0o700)
    settings = Path(source).expanduser() if source else dev.CLOUD_CONFIG / "azure-settings.json"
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
                        raise RuntimeError("A secure terminal is required for hidden API-key entry") from None
                if not value or any(c.isspace() for c in value):
                    raise RuntimeError("API key must be nonempty and contain no whitespace")
                private_write(key, value)
                del value
            private_write(settings, json.dumps(dict(endpoint=endpoint, resource_alias=host.split('.')[0],
                key_file=str(key), pricing_tier=tier)) + "\n")
        configure(dev, settings)
    else:
        dev.check()
        print("Existing Azure credentials and configuration preserved; no input requested.")
    deployment = dev.STATE / "cloud-deployment.env"
    if not deployment.exists():
        for port in range(19444, 19544):
            with socket.socket() as probe:
                try:
                    probe.bind(("127.0.0.1", port))
                except OSError:
                    continue
                break
        else:
            raise RuntimeError("No free cloud IAM port in 19444..19543")
        dev.env_file("cloud-deployment.env", dict(SD6_IAM_PORT=port,
            SD6_CLOUD_IMAGE=dev.PROJECT + "/ocr-service:azure",
            SD6_CLOUD_MIGRATOR_IMAGE=dev.PROJECT + "/migrate:azure"))
    if dev.CLOUD_SELECTION.exists():
        if json.loads(dev.CLOUD_SELECTION.read_text())["state"] != str(dev.STATE):
            raise RuntimeError("Saved cloud selection differs; refusing replacement")
    else:
        dev.CLOUD_CONFIG.mkdir(parents=True, exist_ok=True, mode=0o700)
        private_write(dev.CLOUD_SELECTION, json.dumps(dict(state=str(dev.STATE))) + "\n")
    ensure_networks(dev, ["iam", "g5", "ocr-database", "iam-database", "conversion",
        "tika-conversion", "gotenberg-conversion", "azure-egress"])
    print("Cloud selection saved. Use cloud.sh build, up and status; local commands retain local selection.")


def private_write(path, content):
    with open(path, "x", opener=lambda name, flags: os.open(name, flags, 0o600)) as target:
        target.write(content)


def ensure_networks(dev, names):
    path = dev.STATE / "cloud-networks.json"
    if path.exists():
        if path.is_symlink() or path.stat().st_uid != os.getuid() or path.stat().st_mode & 0o077:
            raise RuntimeError("Private network selection ownership/permissions require review")
        return
    occupied = []
    ids = dev.docker("docker", "network", "ls", "-q").decode().split()
    if ids:
        records = json.loads(dev.docker("docker", "network", "inspect", *ids))
        occupied.extend(ipaddress.ip_network(v["Subnet"]) for r in records
            for v in (r.get("IPAM", {}).get("Config") or []) if v.get("Subnet"))
    for row in Path("/proc/net/route").read_text().splitlines()[1:]:
        fields = row.split()
        destination, mask = fields[1], fields[7]
        if int(mask, 16):
            addr = socket.inet_ntoa(bytes.fromhex(destination)[::-1])
            netmask = socket.inet_ntoa(bytes.fromhex(mask)[::-1])
            occupied.append(ipaddress.ip_network(addr + "/" + netmask, strict=False))
    choices = []
    for block in ["10.240.0.0/12", "192.168.0.0/16", "172.16.0.0/12"]:
        for candidate in ipaddress.ip_network(block).subnets(new_prefix=28):
            if not any(candidate.overlaps(used) for used in occupied if used.version == 4):
                choices.append(candidate)
                occupied.append(candidate)
                if len(choices) == len(names):
                    dev.write("cloud-networks.json", json.dumps(dict(networks={name: dict(ipam=dict(config=[dict(subnet=str(subnet))]))
                        for name, subnet in zip(names, choices)}), indent=2) + "\n")
                    return
    raise RuntimeError("No nonoverlapping private subnets available; no existing network changed")


def prepare_image(dev, requested=None):
    saved = dev.STATE / "build/cloud-image.env"
    if saved.exists():
        selected = dev.example(saved)["SD6_CLOUD_IMAGE"]
        if requested:
            actual = dev.docker("docker", "image", "inspect", "--format", "{{.Id}}", requested).decode().strip()
            if actual != selected:
                raise RuntimeError("Retained cloud image differs; use a new state rather than replacing accepted policy")
        return
    if not requested:
        dev.docker(*dev.compose("build", "ocr-service"), show=True)
        requested = dev.example(dev.STATE / "cloud-deployment.env")["SD6_CLOUD_IMAGE"]
    image_id = dev.docker("docker", "image", "inspect", "--format", "{{.Id}}", requested).decode().strip()
    if not re.fullmatch(r"sha256:[a-f0-9]{64}", image_id):
        raise RuntimeError("Cannot pin the selected cloud image")
    dev.env_file("build/cloud-image.env", dict(SD6_CLOUD_IMAGE=image_id))


def configure(dev, source):
    dev.check()
    settings = json.loads(Path(source).read_text())
    if set(settings) != {"endpoint", "resource_alias", "key_file", "pricing_tier"}:
        raise RuntimeError("Azure settings require endpoint, resource_alias, key_file and pricing_tier only")
    from urllib.parse import urlsplit

    endpoint = urlsplit(settings["endpoint"])
    if (endpoint.scheme != "https" or not endpoint.hostname or endpoint.port not in {None, 443}
            or endpoint.username or endpoint.password or endpoint.path not in {"", "/"}
            or endpoint.query or endpoint.fragment or settings["pricing_tier"] not in {"F0", "S0"}):
        raise RuntimeError("Invalid Azure endpoint or tier")
    key = Path(settings["key_file"])
    if (not key.is_absolute() or key.is_symlink() or not key.is_file() or key.stat().st_uid != os.getuid()
            or key.resolve().is_relative_to(dev.REPO) or key.stat().st_mode & 0o007):
        raise RuntimeError("Provide an existing owner-only key file outside the checkout; no key values")
    if (dev.STATE / "azure.env").exists():
        raise RuntimeError("Existing Azure configuration retained; review it without automatic replacement")
    granted = False
    if key.stat().st_mode & 0o070:
        acl = dev.run(["getfacl", "-cp", "--numeric", str(key)]).decode().splitlines()
        allowed = {"user::rw-", "user::r--", "user:1654:r--", "group::---", "mask::r--", "other::---", ""}
        if not {"user:1654:r--", "group::---", "other::---"}.issubset(acl) or any(line not in allowed for line in acl):
            raise RuntimeError("Azure key has unapproved group/named-user permissions; existing key preserved")
        granted = True
    if not granted:
        dev.grant(key, 1654, "r")
    values = {
        "SD6_AZURE_KEY_FILE": key, "Ocr__Provider": "azure-document-intelligence",
        "AzureDocumentIntelligence__Endpoint": settings["endpoint"].rstrip("/") + "/",
        "AzureDocumentIntelligence__AllowedEndpointHosts__0": endpoint.hostname,
        "AzureDocumentIntelligence__ResourceAlias": settings["resource_alias"],
        "AzureDocumentIntelligence__SubmissionTimeoutSeconds": 15,
        "AzureDocumentIntelligence__RequestTimeoutSeconds": 15,
        "AzureDocumentIntelligence__MaximumExecutionSeconds": 120,
        "AzureDocumentIntelligence__ApiKeyFile": "/run/ocr-signing/azure-api-key",
        "CloudExecution__PricingTier": settings["pricing_tier"], "CloudExecution__SubmissionPaused": "true",
        "CloudExecution__ReservationBytes": 67108864,
        "CheckpointStorage__MaximumRetainedBytes": 1073741824,
        "CheckpointStorage__MaximumBytesPerExecution": 67108864,
        "CheckpointStorage__MaximumPayloadBytes": 20971520,
        "CheckpointStorage__TerminalRetentionSeconds": 86400,
        "DocumentProcessing__MaximumInputBytes": 20971520, "DocumentProcessing__MaximumTextBytes": 2097152,
        "DocumentProcessing__ContractsRoot": "/app/contracts", "DocumentProcessing__MaximumDecodedPixels": 25000000,
        "DocumentProcessing__ExtractionScript": "/app/Engines/process_multiformat.py",
        "DocumentProcessing__ImagePreparationScript": "/app/Engines/prepare_multiformat.py",
        "DocumentProcessing__PdfAssemblyScript": "/app/cloud_pdf.py",
        "DocumentProcessing__TikaEndpoint": "https://ocr-converters:8443/tika/",
        "DocumentProcessing__GotenbergEndpoint": "https://ocr-converters:8443/gotenberg/",
    }
    dev.env_file("azure.env", values)
    print("Azure configured with submission paused. No resource, request or stack action performed.")


def measure(dev):
    build = dev.STATE / "build"
    build.mkdir(exist_ok=True, mode=0o700)
    dev.grant(build, 1654, "rwx")
    target = build / "cloud-manifest.json"
    candidate = "cloud-manifest-" + os.urandom(8).hex() + ".json"
    dev.docker(*dev.compose("run", "--rm", "--no-deps", "--entrypoint", "dotnet",
        "--volume", str(build) + ":/cloud-output", "ocr-service", "OcrService.Api.dll",
        "--cloud-manifest-output", "/cloud-output/" + candidate), show=True)
    measured = build / candidate
    if target.exists():
        if target.read_bytes() != measured.read_bytes():
            raise RuntimeError("Measured cloud policy changed; retained manifest preserved, use a new state")
    else:
        dev.write("build/cloud-manifest.json", measured.read_bytes())
    dev.grant(target, 1654, "r")
    digest = hashlib.sha256(target.read_bytes()).hexdigest()
    pins = build / "cloud-pins.env"
    if pins.exists():
        if dev.example(pins).get("SD6_CLOUD_MANIFEST_SHA256") != digest:
            raise RuntimeError("Retained cloud pin differs; refusing replacement")
    else:
        dev.env_file("build/cloud-pins.env", {"SD6_CLOUD_MANIFEST_SHA256": digest})


def measured_pin(dev, config):
    manifest = dev.STATE / "build/cloud-manifest.json"
    pin = config["services"]["ocr-service"]["environment"].get("Ocr__PolicyManifestSha256", "")
    if manifest.is_symlink() or not manifest.is_file() or hashlib.sha256(manifest.read_bytes()).hexdigest() != pin:
        raise RuntimeError("Missing or mismatched measured cloud manifest; run build.sh")
    image = config["services"]["ocr-service"]["image"]
    saved = dev.example(dev.STATE / "build/cloud-image.env")["SD6_CLOUD_IMAGE"]
    if image != saved or not re.fullmatch(r"sha256:[a-f0-9]{64}", saved):
        raise RuntimeError("Cloud runtime must use its measured immutable image ID")


def submissions(dev, config, paused):
    dev.measured_pin(config)
    if not (dev.STATE / "azure.env").is_file():
        raise RuntimeError("Cloud selection required")
    path = dev.STATE / "azure.env"
    content, count = re.subn(r"(?m)^CloudExecution__SubmissionPaused=.*$",
        "CloudExecution__SubmissionPaused='" + str(paused).lower() + "'", path.read_text())
    if count != 1:
        raise RuntimeError("Missing or ambiguous submission gate; configuration preserved")
    with tempfile.NamedTemporaryFile(mode="w", dir=dev.STATE, delete=False) as target:
        target.write(content)
        name = target.name
    os.replace(name, path)
    dev.docker(*dev.compose("up", "-d", "--no-deps", "--force-recreate", "--no-build", "--pull", "never", "--wait", "ocr-service"), show=True)
    print("Submissions paused." if paused else "Submissions explicitly enabled; use only the authorized synthetic test and pause afterward.")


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
    dev.docker(*dev.compose("exec", "-T", "ocr-service", "/opt/document/bin/python", "-I", "-B", "-c", probe))
    tables = dev.docker(*dev.compose("exec", "-T", "ocr-db", "psql", "-U", "ocr_admin", "-d", "ocr", "-Atc",
        "SELECT count(*) FROM information_schema.tables WHERE table_schema='ocr_service' AND table_name IN "
        "('jobs','outbox','event_identities','provider_executions','provider_payloads','checkpoint_capacity','provider_rate');"))
    if tables.strip() != b"7":
        raise RuntimeError("Cloud database migrations are incomplete")
    print("PASS: cloud migrations, worker-role TLS broker connectivity, TLS converters and preparation tools; no Azure request.")
