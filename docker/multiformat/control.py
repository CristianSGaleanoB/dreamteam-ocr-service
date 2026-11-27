#!/usr/bin/env python3
"""Local Compose preparation and explicitly invoked startup; never prints private config."""

import argparse
import hashlib
import json
import os
import re
import ssl
import stat
import subprocess
import sys
from pathlib import Path

WORKSPACE = Path(__file__).resolve().parents[3]
SERVICE = WORKSPACE / "ocr-service"
LOCAL = SERVICE / "docker/.local/multiformat"
PRIVATE = [
    "paperless-ngx/.env",
    "paperless-ngx/PaperlessAcl/.env",
    "ocr-service/.env",
    "ocr-service/iam/.env",
]
FILES = [
    "compose.yaml",
    "compose.iam.yaml",
    "compose.integration.yaml",
    "compose.local-ocr.yaml",
    "compose.general.yaml",
    "compose.jpeg.yaml",
    "compose.compatibility-v4.yaml",
]
DEPENDENCIES = [
    "postgres",
    "keycloak",
    "django-db",
    "ocr-db",
    "g5-broker",
    "legacy-broker",
]
APPLICATIONS = ["ocr-service", "acl", "django"]
CONVERTERS = ["tika", "gotenberg", "ocr-converters"]
ENV = dict(
    os.environ,
    BUILDX_GIT_INFO="false",
    BUILDX_GIT_CHECK_DIRTY="false",
    BUILDX_GIT_LABELS="false",
    BUILDX_NO_DEFAULT_ATTESTATIONS="1",
    COMPOSE_PROJECT_NAME="sd6-ocr-local",
    COMPOSE_REMOVE_ORPHANS="false",
)


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def command(args, *, capture=True):
    return subprocess.run(
        args, cwd=WORKSPACE, env=ENV, capture_output=capture, text=True, check=False
    )


def compose(*args, multiformat=True):
    cmd = ["docker", "compose"]
    for path in PRIVATE:
        cmd += ["--env-file", str(WORKSPACE / path)]
    pins = LOCAL / "deployment-pins.env"
    if multiformat and pins.is_file():
        cmd += ["--env-file", str(pins)]
    cmd += ["-p", "sd6-ocr-local"]
    for name in FILES + (["compose.multiformat.yaml"] if multiformat else []):
        cmd += ["-f", str(SERVICE / "docker/compose" / name)]
    return cmd + list(args)


def model(multiformat=True):
    result = command(compose("config", "--format", "json", multiformat=multiformat))
    if result.returncode:
        raise RuntimeError(
            "Compose configuration failed; check required env-file/key names locally. Resolved private values are suppressed."
        )
    return json.loads(result.stdout)


def source_fingerprints():
    files = [
        SERVICE / "Dockerfile",
        SERVICE / "Dockerfile.dockerignore",
        WORKSPACE / "paperless-ngx/Dockerfile",
        WORKSPACE / "paperless-ngx/.dockerignore",
        WORKSPACE / "paperless-ngx/PaperlessAcl/Dockerfile",
        WORKSPACE / "paperless-ngx/PaperlessAcl/Dockerfile.dockerignore",
    ]
    # Traverse only ordinary build inputs, never metadata or private configuration.
    roots = [
        "ocr-service/src",
        "ocr-service/contracts",
        "ocr-service/docker/multiformat",
        "ocr-service/docker/compose",
        "ocr-service/docker/manifests",
        "paperless-ngx/src",
        "paperless-ngx/src-ui",
        "paperless-ngx/docker/rootfs",
        "paperless-ngx/PaperlessAcl/src",
        "paperless-ngx/contracts/ocr",
    ]
    omitted = {
        ".git",
        ".venv",
        "node_modules",
        "bin",
        "obj",
        "__pycache__",
        ".angular",
        "dist",
        "coverage",
    }
    for relative in roots:
        for directory, folders, names in os.walk(WORKSPACE / relative):
            folders[:] = sorted(n for n in folders if n not in omitted)
            for name in sorted(names):
                if name.startswith((".git", ".env")) or name.endswith(
                    (".key", ".pem", ".pfx", ".p12")
                ):
                    continue
                path = Path(directory) / name
                if path.is_file() and not path.is_symlink():
                    files.append(path)
    for relative in [
        "ocr-service/global.json",
        "ocr-service/Directory.Build.props",
        "ocr-service/Directory.Packages.props",
        "paperless-ngx/pyproject.toml",
        "paperless-ngx/uv.lock",
    ]:
        files.append(WORKSPACE / relative)
    return {str(p.relative_to(WORKSPACE)): sha(p) for p in sorted(set(files))}


def identity_is_mapped(kind, identity, mapping=None):
    try:
        lines = (
            mapping
            if mapping is not None
            else Path("/proc/self/" + kind + "_map").read_text()
        )
        return any(
            start <= identity < start + length
            for start, _, length in (
                map(int, line.split()) for line in lines.splitlines()
            )
        )
    except (OSError, ValueError):
        return False


def mode_allows_read(metadata, uid, gid):
    if metadata.st_uid == uid:
        return bool(metadata.st_mode & stat.S_IRUSR)
    if metadata.st_gid == gid:
        return bool(metadata.st_mode & stat.S_IRGRP)
    return bool(metadata.st_mode & stat.S_IROTH)


def converter_tls_permissions(service):
    errors = []
    pending = []
    if service.get("user") != "1654:1654":
        return ["Gateway must retain its configured non-root UID/GID 1654"], pending
    mounts = {m["target"]: Path(m["source"]) for m in service["volumes"]}
    key = mounts["/run/converter-tls/server.key"]
    if key.is_file() and key.stat().st_mode & 0o007:
        errors.append("Converter private key must deny all access to other users")
    if not identity_is_mapped("uid", 1654) or not identity_is_mapped("gid", 1654):
        pending.append(
            "Gateway TLS file ownership is not verifiable in this user namespace; run tls-check on the Docker host"
        )
        return errors, pending
    for target in ["/run/converter-tls/server.crt", "/run/converter-tls/server.key"]:
        path = mounts[target]
        if path.is_file() and not mode_allows_read(path.stat(), 1654, 1654):
            pending.append(
                "Gateway TLS read access needs a runtime check (including any file ACL): "
                + target
                + "; run tls-check"
            )
    return errors, pending


def validate(config=None):
    config = config or model()
    baseline = model(False)
    services = config["services"]
    errors = []
    pending = []

    def require(test, description):
        if not test:
            errors.append(description)

    require(config["name"] == "sd6-ocr-local", "Project name must remain sd6-ocr-local")
    for name in DEPENDENCIES + APPLICATIONS + CONVERTERS:
        require(name in services, "Missing service " + name)
    for name in DEPENDENCIES:
        require(
            services[name] == baseline["services"][name],
            "Existing dependency configuration changed: " + name,
        )
    require(
        config.get("volumes") == baseline.get("volumes"),
        "Existing named volume definitions changed",
    )
    ocr = services["ocr-service"]
    acl = services["acl"]
    django = services["django"]
    for name in ["ocr-service", "acl"] + CONVERTERS:
        require(
            not services[name].get("ports"),
            "Unexpected published internal endpoint: " + name,
        )
    require(
        django.get("ports") == baseline["services"]["django"].get("ports"),
        "Django published port changed",
    )
    require(
        any(
            str(p.get("published")) == "18000" and p.get("host_ip") == "127.0.0.1"
            for p in django.get("ports", [])
        ),
        "Django must bind only loopback port 18000",
    )
    for key in ["conversion", "tika-conversion", "gotenberg-conversion"]:
        require(
            config["networks"][key].get("internal") is True,
            "Converter network must be internal: " + key,
        )
    require(
        set(services["tika"]["networks"]) == {"tika-conversion"},
        "Tika must only join its internal backend network",
    )
    require(
        set(services["gotenberg"]["networks"]) == {"gotenberg-conversion"},
        "Gotenberg must only join its internal backend network",
    )
    require(
        "conversion" not in django["networks"] and "conversion" not in acl["networks"],
        "Django/ACL must not access converter endpoints",
    )
    require(ocr["build"].get("target") == "multiformat-local", "Wrong OCR image target")
    expected = {
        "Engine__Profile": "General",
        "Engine__MultiformatEnabled": "true",
        "Engine__ImagePreparationEnabled": "true",
        "Engine__MaximumInputBytes": "20971520",
        "Engine__MaximumPages": "1000",
        "Engine__MaximumDecodedPixels": "25000000",
        "Engine__DeadlineSeconds": "120",
        "Engine__MaximumConcurrency": "1",
        "Engine__MaximumTextBytes": "2097152",
        "Engine__MaximumPdfBytes": "20971520",
        "Engine__MaximumCapturedCharacters": "2097152",
        "Engine__ManifestSha256": "e45d77e84c09faf22fea6d79533451a375922ea1ddb3833f989ec963ecfb320e",
        "Broker__Enabled": "true",
        "G5__Enabled": "true",
        "G5__IntakeEnabled": "true",
        "G5__AuthoritativeEnabled": "true",
        "Trust__Enabled": "true",
        "Artifacts__Enabled": "true",
        "Authentication__AllowInsecureIsolatedAuthority": "false",
        "Database__AllowUnencryptedIsolatedDatabase": "false",
    }
    for key, value in expected.items():
        require(
            str(ocr["environment"].get(key)) == value,
            "Required OCR setting mismatch: " + key,
        )
    for key, value in {
        "OCR_SERVICE_MICROSERVICE": "true",
        "PAPERLESS_OCR_G1_ENABLED": "true",
        "PAPERLESS_OCR_G5_CONNECTOR_ENABLED": "true",
        "PAPERLESS_OCR_SERVICE_PROFILE": "general-multiformat",
    }.items():
        require(
            django["environment"].get(key) == value,
            "Required Django setting mismatch: " + key,
        )
    for key in [
        "PAPERLESS_REMOTE_OCR_ENGINE",
        "PAPERLESS_REMOTE_OCR_API_KEY",
        "PAPERLESS_REMOTE_OCR_ENDPOINT",
    ]:
        require(
            not django["environment"].get(key),
            "Unexpected remote cloud engine configuration: " + key,
        )
    require(
        all(
            acl["environment"].get(key) == "true"
            for key in [
                "Acl__G5__Enabled",
                "Acl__G5__Intake__Enabled",
                "Acl__G5__Reprocess__Enabled",
            ]
        ),
        "ACL intake and reprocess must remain enabled",
    )
    require(
        acl["environment"].get("Acl__G5__Runtime__CatalogRoot")
        == "/app/canonical-contracts",
        "ACL catalog path must match its existing Dockerfile COPY destination",
    )
    manifest = LOCAL / "multiformat-manifest.json"
    pin = ocr["environment"].get("Engine__MultiformatManifestSha256", "")
    if not manifest.is_file() or not re.fullmatch("[a-f0-9]{64}", pin):
        pending.append(
            "Build/export the measured image manifest and deployment-pins.env"
        )
    else:
        require(sha(manifest) == pin, "Exported manifest pin mismatch")
        require(
            acl["environment"].get("Acl__G5__Runtime__MultiformatEngineDigest") == pin,
            "ACL/service multiformat pins differ",
        )
        binding = json.loads(manifest.read_text())
        for name, key in [
            ("tika", "Engine__TikaEndpoint"),
            ("gotenberg", "Engine__GotenbergEndpoint"),
        ]:
            aux = binding["auxiliaries"][name]
            require(
                aux["endpoint"] == ocr["environment"][key],
                name + " manifest endpoint mismatch",
            )
            require(
                services[name]["image"] == aux["version"],
                name + " image identity mismatch",
            )
    missing = []
    for name, service in services.items():
        for mount in service.get("volumes", []):
            if mount["type"] != "bind":
                continue
            path = Path(mount["source"])
            if not path.exists():
                missing.append(
                    {"service": name, "target": mount["target"], "source": str(path)}
                )
            if mount["target"].startswith("/run/"):
                require(
                    mount.get("read_only") is True,
                    "Private/public configuration bind must be read-only: "
                    + name
                    + " "
                    + mount["target"],
                )
        file_keys = {
            "Broker__PasswordFile",
            "Broker__CertificateAuthorityFile",
            "Trust__RegistryPath",
            "Trust__SigningKeyPath",
            "Acl__G5__Runtime__BrokerPasswordFile",
            "Acl__G5__Runtime__CertificateAuthorityFile",
            "Acl__G5__Runtime__SigningKeyFile",
            "Acl__G5__Runtime__RegistryFile",
            "Kestrel__Certificates__Default__Path",
            "Kestrel__Certificates__Default__KeyPath",
            "PAPERLESS_DBPASS_FILE",
            "PAPERLESS_SECRET_KEY_FILE",
            "PAPERLESS_OCR_G5_SECRET_FILE",
            "PAPERLESS_OCR_G5_CA_FILE",
            "POSTGRES_PASSWORD_FILE",
        }
        for key, value in service.get("environment", {}).items():
            if key not in file_keys or not value:
                continue
            for mount in service.get("volumes", []):
                if mount["type"] != "bind":
                    continue
                target = Path(mount["target"])
                if not Path(value).is_relative_to(target):
                    continue
                source = Path(mount["source"]) / Path(value).relative_to(target)
                require(
                    source.is_file(),
                    "Required file-backed setting missing: " + name + " " + key,
                )
                break
    if missing:
        pending += [
            "Missing bind: " + item["service"] + " " + item["source"]
            for item in missing
        ]
    connection = (
        ocr["environment"].get("ConnectionStrings__OcrDb", "").replace(" ", "").lower()
    )
    require(
        "sslmode=verifyfull" in connection, "OCR database must retain VerifyFull TLS"
    )
    canonical = (
        WORKSPACE / "paperless-ngx/contracts/ocr/profiles/general-document.v2.json"
    )
    require(
        sha(canonical)
        == sha(SERVICE / "contracts/catalog/profiles/general-document.v2.json"),
        "Canonical and service General profile copies differ",
    )
    require(
        sha(SERVICE / "contracts/manifest.sha256")
        == "374a2048e143ed6e6aaf6a2c80d37706739eb425e973fe238f9992844f0bf8d2",
        "Contract distribution manifest differs from qualified source",
    )
    mounts = {
        m["target"]: Path(m["source"]) for m in services["ocr-converters"]["volumes"]
    }
    cert = mounts["/run/converter-tls/server.crt"]
    key = mounts["/run/converter-tls/server.key"]
    ca = mounts["/run/ocr-public"] / "ca.pem"
    if cert.is_file() and key.is_file() and ca.is_file():
        verified = command(
            [
                "openssl",
                "verify",
                "-CAfile",
                str(ca),
                "-verify_hostname",
                "ocr-converters",
                str(cert),
            ]
        )
        require(
            verified.returncode == 0,
            "Converter certificate must be current, trusted by the existing CA, and cover ocr-converters",
        )
        try:
            context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            context.load_cert_chain(cert, key)
        except (OSError, ssl.SSLError):
            errors.append("Converter certificate/key cannot be loaded together")
    tls_errors, tls_pending = converter_tls_permissions(services["ocr-converters"])
    errors += tls_errors
    pending += tls_pending
    report = {
        "status": "CONFIGURATION VALID; STARTUP PREREQUISITES PENDING"
        if pending and not errors
        else "PASS"
        if not errors
        else "FAIL",
        "project": config["name"],
        "service_count": len(services),
        "services": sorted(services),
        "configuration_errors": errors,
        "startup_blockers": pending,
        "compose_config_valid": True,
        "existing_dependency_definitions_preserved": not any(
            "dependency configuration" in e for e in errors
        ),
        "named_volumes": sorted(v["name"] for v in config["volumes"].values()),
        "url": "http://localhost:18000",
        "private_values_printed": False,
        "containers_started": False,
        "historical_tmp_overlay_exists": Path("/tmp/sd6-kikiki-profile.yaml").exists(),
        "historical_overlay_recovery": "Not recovered; explicit new opt-in multiformat configuration",
    }
    return report


def daemon():
    result = command(["docker", "info", "--format", "{{.ServerVersion}}"])
    if result.returncode:
        raise RuntimeError(
            "Docker daemon access unavailable; no build or container action performed"
        )


def tls_check():
    daemon()
    service = model()["services"]["ocr-converters"]
    if service.get("user") != "1654:1654":
        raise RuntimeError("Gateway must retain its configured non-root UID/GID 1654")
    probe = """import os,ssl,stat
from pathlib import Path
assert (os.getuid(),os.getgid()) == (1654,1654)
key=Path('/run/converter-tls/server.key')
assert not stat.S_IMODE(key.stat().st_mode) & 0o007
server=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
server.load_cert_chain('/run/converter-tls/server.crt',key)
ssl.create_default_context(cafile='/run/ocr-public/ca.pem')
"""
    result = command(
        compose(
            "run",
            "--rm",
            "--no-deps",
            "--pull",
            "never",
            "--entrypoint",
            "/opt/ocr/bin/python",
            "ocr-converters",
            "-I",
            "-B",
            "-c",
            probe,
        )
    )
    if result.returncode:
        raise RuntimeError(
            "Gateway identity cannot securely load the mounted TLS pair/CA; inspect host permissions and user-namespace mapping. Private output suppressed"
        )
    print(
        "PASS: gateway UID/GID 1654 securely loaded the mounted certificate/key and CA; no service restarted"
    )


def image_ids():
    result = command(
        [
            "docker",
            "image",
            "inspect",
            *[f"sd6-ocr-local/{name}:local" for name in APPLICATIONS],
        ]
    )
    if result.returncode:
        raise RuntimeError("Required built application images are unavailable")
    return {
        name: item["Id"] for name, item in zip(APPLICATIONS, json.loads(result.stdout))
    }


def dependency_inventory():
    names = ["sd6-ocr-local-" + name + "-1" for name in DEPENDENCIES]
    result = command(["docker", "inspect", *names])
    if result.returncode:
        raise RuntimeError(
            "Existing dependency containers must all exist; refusing to create replacement stateful services"
        )
    entries = json.loads(result.stdout)
    for item in entries:
        if (
            item["Config"].get("Labels", {}).get("com.docker.compose.project")
            != "sd6-ocr-local"
        ):
            raise RuntimeError("Dependency container belongs to another project")
    return {
        item["Name"]: {
            "id": item["Id"],
            "image": item["Image"],
            "mounts": sorted(
                item["Mounts"],
                key=lambda mount: (
                    mount.get("Type", ""),
                    mount.get("Destination", ""),
                    mount.get("Source", ""),
                    mount.get("Name", ""),
                ),
            ),
        }
        for item in entries
    }


def build():
    daemon()
    report = validate()
    if report["configuration_errors"]:
        raise RuntimeError("Configuration errors must be corrected before build")
    LOCAL.mkdir(parents=True, exist_ok=True)
    auxiliaries = json.loads(
        (SERVICE / "docker/multiformat/auxiliaries.json").read_text()
    )
    for auxiliary in auxiliaries.values():
        reference = auxiliary["version"]
        if (
            command(["docker", "image", "inspect", reference]).returncode
            and command(["docker", "pull", reference], capture=False).returncode
        ):
            raise RuntimeError(
                "Cannot obtain pinned conversion image; build/start remain incomplete"
            )
    # This command builds only; no application or dependency container is started.
    if command(compose("build", *APPLICATIONS), capture=False).returncode:
        raise RuntimeError("Application image build failed")
    export = [
        "docker",
        "buildx",
        "build",
        "--provenance=false",
        "--target",
        "multiformat-manifests",
        "--output",
        "type=local,dest=" + str(LOCAL),
        "-f",
        str(SERVICE / "Dockerfile"),
        str(SERVICE),
    ]
    if command(export, capture=False).returncode:
        raise RuntimeError("Measured manifest export failed")
    stamp = {"images": image_ids(), "source_sha256": source_fingerprints()}
    (LOCAL / "build-state.json").write_text(json.dumps(stamp, indent=2) + "\n")
    print(
        "Built three application images and exported measured pins; no containers started."
    )


def start():
    daemon()
    report = validate()
    _, tls_pending = converter_tls_permissions(model()["services"]["ocr-converters"])
    other_pending = [
        item for item in report["startup_blockers"] if item not in tls_pending
    ]
    if report["configuration_errors"] or other_pending:
        raise RuntimeError(
            "Run validate and resolve all startup prerequisites before start"
        )
    stamp = json.loads((LOCAL / "build-state.json").read_text())
    if (
        stamp["images"] != image_ids()
        or stamp["source_sha256"] != source_fingerprints()
    ):
        raise RuntimeError("Built images/source drift detected; rebuild before start")
    tls_check()
    before = dependency_inventory()
    # Existing dependency IDs and persistent mounts must survive startup unchanged.
    if command(
        compose(
            "up",
            "-d",
            "--no-recreate",
            "--no-build",
            "--pull",
            "never",
            "--wait",
            *DEPENDENCIES,
        ),
        capture=False,
    ).returncode:
        raise RuntimeError("Dependency startup failed")
    if dependency_inventory() != before:
        raise RuntimeError(
            "Existing dependency identity/mounts changed; stop for human review"
        )
    # Bypass s6 initialization and force PostgreSQL read-only before Django setup.
    # Refuse pending migrations instead of letting ordinary image startup apply them.
    preflight = """import os
from pathlib import Path
os.environ['PGOPTIONS'] = '-c default_transaction_read_only=on'
for name in ['PAPERLESS_DBPASS', 'PAPERLESS_SECRET_KEY']:
    os.environ[name] = Path(os.environ[name + '_FILE']).read_text().rstrip('\\r\\n')
os.environ['DJANGO_SETTINGS_MODULE'] = 'paperless.settings'
import django
django.setup()
from django.db import connection
from django.db.migrations.executor import MigrationExecutor
with connection.cursor() as cursor:
    cursor.execute('SHOW transaction_read_only')
    if cursor.fetchone()[0] != 'on':
        raise RuntimeError('Migration preflight must use a read-only PostgreSQL session')
executor = MigrationExecutor(connection)
if executor.migration_plan(executor.loader.graph.leaf_nodes()):
    raise RuntimeError('Pending Django migrations require separate review')
print('Django read-only migration preflight passed')
"""
    if command(
        compose(
            "run",
            "--rm",
            "--no-deps",
            "--entrypoint",
            "python3",
            "django",
            "-c",
            preflight,
        ),
        capture=False,
    ).returncode:
        raise RuntimeError(
            "Read-only Django migration preflight failed; application startup withheld"
        )
    if command(
        compose(
            "up",
            "-d",
            "--no-deps",
            "--no-build",
            "--pull",
            "never",
            "--wait",
            *CONVERTERS,
        ),
        capture=False,
    ).returncode:
        raise RuntimeError("Converter readiness failed")
    if command(
        compose(
            "up",
            "-d",
            "--no-deps",
            "--no-build",
            "--pull",
            "never",
            "--wait",
            "ocr-service",
            "acl",
        ),
        capture=False,
    ).returncode:
        raise RuntimeError("OCR/ACL startup failed")
    if command(
        compose(
            "up", "-d", "--no-deps", "--no-build", "--pull", "never", "--wait", "django"
        ),
        capture=False,
    ).returncode:
        raise RuntimeError("Django startup failed")
    verify()


def verify():
    daemon()
    config = model()
    expected_images = image_ids()
    for service in DEPENDENCIES + APPLICATIONS + CONVERTERS:
        result = command(["docker", "inspect", "sd6-ocr-local-" + service + "-1"])
        if result.returncode:
            raise RuntimeError("Missing container: " + service)
        item = json.loads(result.stdout)[0]
        if not item["State"]["Running"]:
            raise RuntimeError("Container is not running: " + service)
        health = item["State"].get("Health", {}).get("Status")
        if health and health != "healthy":
            raise RuntimeError("Container is not healthy: " + service)
        if service in APPLICATIONS and item["Image"] != expected_images[service]:
            raise RuntimeError(
                "Container uses a different application image: " + service
            )
        env = dict(
            value.split("=", 1) for value in item["Config"]["Env"] if "=" in value
        )
        keys = {
            "ocr-service": [
                "Engine__Profile",
                "Engine__MultiformatEnabled",
                "Engine__ManifestSha256",
                "Engine__MultiformatManifestSha256",
            ],
            "acl": [
                "Acl__G5__Enabled",
                "Acl__G5__Intake__Enabled",
                "Acl__G5__Reprocess__Enabled",
                "Acl__G5__Runtime__EngineDigest",
                "Acl__G5__Runtime__MultiformatEngineDigest",
            ],
            "django": [
                "OCR_SERVICE_MICROSERVICE",
                "PAPERLESS_OCR_SERVICE_PROFILE",
                "PAPERLESS_OCR_G5_CONNECTOR_ENABLED",
            ],
        }.get(service, [])
        for key in keys:
            if env.get(key) != config["services"][service]["environment"].get(key):
                raise RuntimeError("Running setting differs: " + service + " " + key)
        print(service + ": running" + (" / " + health if health else ""))
    probe = "import ssl,urllib.request; c=ssl.create_default_context(cafile='/run/ocr-public/ca.pem'); assert urllib.request.urlopen('https://acl:8443/health/ready',context=c,timeout=8).status==200; print('ACL HTTPS readiness reachable from Django')"
    if command(
        compose("exec", "-T", "django", "python3", "-c", probe), capture=False
    ).returncode:
        raise RuntimeError("Django-to-ACL TLS health failed")
    settings = "from django.conf import settings; from documents import ocr_general; assert settings.OCR_SERVICE_MICROSERVICE and settings.OCR_SERVICE_MICROSERVICE_CONFIGURED; assert settings.OCR_SERVICE_PROFILE=='general-multiformat'; assert ocr_general.multiformat_enabled(); print('Selected backend: microservice; profile: general-multiformat; formats:',len(ocr_general.input_media_types()))"
    if command(
        compose(
            "exec",
            "-T",
            "django",
            "s6-envdir",
            "/run/s6/container_environment",
            "python3",
            "manage.py",
            "shell",
            "-c",
            settings,
        ),
        capture=False,
    ).returncode:
        raise RuntimeError("Django backend/profile verification failed")
    manifest = "import hashlib,os; from pathlib import Path; assert hashlib.sha256(Path('/app/deployment/multiformat-manifest.json').read_bytes()).hexdigest()==os.environ['Engine__MultiformatManifestSha256']; print('Running OCR manifest matches configured multiformat pin')"
    if command(
        compose(
            "exec",
            "-T",
            "ocr-service",
            "/opt/ocr/bin/python",
            "-I",
            "-B",
            "-c",
            manifest,
        ),
        capture=False,
    ).returncode:
        raise RuntimeError("Running manifest verification failed")
    print(
        "Configured microservice backend confirmed. Actual OCR attribution/canonical results need separately authorized document execution."
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "action",
        choices=["validate", "tls-check", "build", "start", "verify", "logs", "ps"],
    )
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    try:
        if args.action == "validate":
            report = validate()
            if args.report:
                args.report.parent.mkdir(parents=True, exist_ok=True)
                args.report.write_text(json.dumps(report, indent=2) + "\n")
            print(json.dumps(report, indent=2))
            return 1 if report["configuration_errors"] else 0
        if args.action == "tls-check":
            tls_check()
        elif args.action == "build":
            build()
        elif args.action == "start":
            start()
        elif args.action == "verify":
            verify()
        elif args.action == "logs":
            return command(
                compose(
                    "logs", "--follow", "--tail", "100", *APPLICATIONS, *CONVERTERS
                ),
                capture=False,
            ).returncode
        elif args.action == "ps":
            return command(compose("ps", "--all"), capture=False).returncode
    except (OSError, ValueError, KeyError, RuntimeError) as error:
        print("BLOCKED: " + str(error), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
