#!/usr/bin/env python3
"""Independent local OCR provisioning. Secret handling is a Critical-review draft."""

import argparse
import base64
import hashlib
import json
import os
import re
import secrets
import shutil
import socket
import subprocess
import sys
from datetime import datetime, timedelta, timezone
from pathlib import Path
from types import SimpleNamespace

from operation_lock import locked

REPO = Path(__file__).resolve().parents[2]
COMPONENT = "ocr"
identity = hashlib.sha256(str(REPO).encode()).hexdigest()[:12]
state_root = (
    Path(os.environ.get("XDG_STATE_HOME", str(Path.home() / ".local/state"))) / "sd6"
)
# Provider selection (local / azure-document-intelligence) reuses the same
# state directory, project, database, broker and Keycloak.
STATE = (
    Path(
        os.environ.get(
            "SD6_OCR_STATE",
            os.environ.get("SD6_OCR_DEV_STATE", str(state_root / ("ocr-" + identity))),
        )
    )
    .expanduser()
    .resolve()
)
recorded_project = "ocr"
if (STATE / "ready.json").is_file():
    recorded_project = json.loads((STATE / "ready.json").read_text()).get(
        "project",
        "sd6-ocr-dev",
    )
PROJECT = os.environ.get(
    "SD6_OCR_PROJECT",
    os.environ.get("SD6_OCR_DEV_PROJECT", recorded_project),
)
if not re.fullmatch(r"[a-z0-9][a-z0-9_-]+", PROJECT):
    raise RuntimeError("Invalid OCR Compose project identity")
FILES = ["compose.iam.yaml", "compose.runtime.yaml", "compose.standalone.yaml"]
SEARCH_FILE = "compose.search.yaml"
SERVICES = [
    "postgres",
    "keycloak",
    "ocr-db",
    "g5-broker",
    "tika",
    "gotenberg",
    "ocr-converters",
    "ocr-service",
]
SEARCH_SERVICES = ["search-broker", "elasticsearch", "search-api"]


def search_enabled():
    """Unified Search is available only in states provisioned with it (US-55).

    Pre-search states behave exactly as before, plus a notice where relevant.
    """
    return (STATE / "search.env").is_file()

RESOURCE_VOLUMES = [
    "ocr-database",
    "g5-broker-data",
    "iam-data",
    "search-engine-data",
    "search-broker-data",
]
RESOURCE_NETWORKS = [
    "iam",
    "g5",
    "ocr-database",
    "iam-database",
    "conversion",
    "tika-conversion",
    "gotenberg-conversion",
    "search",
]
RESOURCE_PROJECT = recorded_project
if (STATE / "ready.json").is_file():
    RESOURCE_PROJECT = json.loads((STATE / "ready.json").read_text()).get(
        "retained_project", PROJECT
    )
else:
    RESOURCE_PROJECT = PROJECT


def run(args, *, data=None, show=False):
    result = subprocess.run(args, input=data, capture_output=True, check=False)
    if result.returncode:
        raise RuntimeError(
            "Command failed: "
            + Path(args[0]).name
            + " (private output suppressed; use the documented service logs)"
        )
    if show:
        sys.stdout.buffer.write(result.stdout)
    return result.stdout


def environment():
    # Do not let unrelated exported application/Compose settings override generated inputs.
    allowed = {
        "PATH",
        "HOME",
        "DOCKER_HOST",
        "DOCKER_CONTEXT",
        "DOCKER_CONFIG",
        "XDG_RUNTIME_DIR",
        "SSH_AUTH_SOCK",
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "NO_PROXY",
    }
    result = {k: v for k, v in os.environ.items() if k in allowed}
    result.update(
        BUILDX_GIT_INFO="false",
        BUILDX_GIT_CHECK_DIRTY="false",
        BUILDX_GIT_LABELS="false",
        BUILDX_NO_DEFAULT_ATTESTATIONS="1",
        COMPOSE_REMOVE_ORPHANS="false",
    )
    result["SD6_OCR_PROVIDER"] = selected_provider()
    return result


def compose_without_azure(*args):
    """Compose command without the Azure provider overlay (for Local OCR selection).

    Identical to compose() but never includes azure.env or compose.cloud.yaml,
    so Ocr__Provider resolves to the default (local). Used for provider switching:
    selecting Local OCR on a system that previously had Azure configured.
    """
    command = [
        "docker",
        "compose",
        "--env-file",
        str(STATE / "compose.env"),
        "--env-file",
        str(STATE / "ocr.env"),
        "--env-file",
        str(STATE / "iam.env"),
    ]
    if (STATE / "build/deployment-pins.env").is_file():
        command += ["--env-file", str(STATE / "build/deployment-pins.env")]
    if search_enabled():
        command += ["--env-file", str(STATE / "search.env")]
    command += ["-p", PROJECT]
    for filename in FILES:
        command += ["-f", str(REPO / "docker/compose" / filename)]
    if search_enabled():
        command += ["-f", str(REPO / "docker/compose" / SEARCH_FILE)]
    if (STATE / "network-plan.json").exists():
        command += ["-f", str(STATE / "network-plan.json")]
    if (STATE / "retained-resources.env").is_file():
        command += [
            "--env-file",
            str(STATE / "retained-resources.env"),
            "-f",
            str(REPO / "docker/compose/compose.retained-resources.yaml"),
        ]
    return command + list(args)


PROVIDERS = {"local", "azure-document-intelligence"}


def provider_selection_path():
    return STATE / "provider.json"


def provider_selection():
    path = provider_selection_path()
    if path.is_symlink():
        raise RuntimeError("Invalid provider selection: symlink not allowed")
    if not path.exists():
        return {"version": 1, "provider": "local", "azure_recovery": False}
    if not path.is_file():
        raise RuntimeError("Invalid provider selection: not a regular file")
    if path.stat().st_uid != os.getuid() or path.stat().st_mode & 0o077:
        raise RuntimeError("Invalid provider selection ownership/permissions")
    try:
        data = json.loads(path.read_text())
    except (OSError, ValueError):
        raise RuntimeError("Invalid provider selection file")
    if not isinstance(data, dict):
        data = {}
    provider = data.get("provider")
    if not isinstance(provider, str) or provider not in PROVIDERS:
        raise RuntimeError("Invalid provider selection: unsupported provider")
    if (
        set(data) - {"version", "provider", "azure_recovery"}
        or type(data.get("azure_recovery", False)) is not bool
    ):
        raise RuntimeError("Invalid provider selection fields")
    if type(data.get("version")) is not int or data["version"] != 1:
        raise RuntimeError("Invalid provider selection: unsupported version")
    return data


def selected_provider():
    return provider_selection()["provider"]


def cloud_recovery_enabled():
    selected = provider_selection()
    return selected["provider"] == "azure-document-intelligence" or selected.get(
        "azure_recovery", False
    )


def compose(*args, provider=None, recovery=None):
    command = [
        "docker",
        "compose",
        "--env-file",
        str(STATE / "compose.env"),
        "--env-file",
        str(STATE / "ocr.env"),
        "--env-file",
        str(STATE / "iam.env"),
    ]
    if (STATE / "build/deployment-pins.env").is_file():
        command += ["--env-file", str(STATE / "build/deployment-pins.env")]
    if search_enabled():
        command += ["--env-file", str(STATE / "search.env")]
    provider = provider or selected_provider()
    recovery = cloud_recovery_enabled() if recovery is None else recovery
    cloud = provider == "azure-document-intelligence" or recovery
    # Azure provider overlay reuses the same project and services; it only adds
    # Azure credentials and provider selection environment variables.
    if cloud:
        if not (STATE / "azure.env").is_file():
            raise RuntimeError("Azure selected but azure.env missing")
        import cloud_onboarding

        policy = cloud_onboarding.accepted_policy(
            SimpleNamespace(STATE=STATE, run=run, example=example)
        )
        command += ["--env-file", str(STATE / "azure.env")]
        pointer = STATE / "build/cloud-current.env"
        if pointer.exists():
            command += ["--env-file", str(pointer)]
        else:
            command += [
                "--env-file",
                str(policy / "cloud-pins.env"),
                "--env-file",
                str(policy / "cloud-image.env"),
            ]
    command += ["-p", PROJECT]
    for filename in FILES:
        command += ["-f", str(REPO / "docker/compose" / filename)]
    if (STATE / "network-plan.json").exists():
        command += ["-f", str(STATE / "network-plan.json")]
    if cloud:
        command += ["-f", str(REPO / "docker/compose/compose.cloud.yaml")]
    if search_enabled():
        command += ["-f", str(REPO / "docker/compose" / SEARCH_FILE)]
    if (STATE / "retained-resources.env").is_file():
        command += [
            "--env-file",
            str(STATE / "retained-resources.env"),
            "-f",
            str(REPO / "docker/compose/compose.retained-resources.yaml"),
        ]
    return command + list(args)


def docker(
    *args,
    show=False,
    provider=None,
    data=None,
    operation="Docker operation",
    environment_overrides=None,
):
    settings = environment()
    if provider is not None:
        settings["SD6_OCR_PROVIDER"] = provider
    settings.update(environment_overrides or {})
    result = subprocess.run(
        args, env=settings, input=data, capture_output=True, check=False
    )
    if result.returncode:
        raise RuntimeError(
            f"{operation} failed (exit {result.returncode}; resolved configuration and private output suppressed)"
        )
    if show:
        # Generated passwords are 256-bit hexadecimal values. Redact them even
        # if a dependency unexpectedly includes one in its container logs.
        sys.stdout.buffer.write(
            re.sub(
                rb"(?<![a-fA-F0-9])[a-fA-F0-9]{64}(?![a-fA-F0-9])",
                b"[redacted-256-bit-value]",
                result.stdout,
            )
        )
    return result.stdout


def write(relative, value, mode=0o600):
    path = STATE / relative
    path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    with path.open("xb") as target:
        target.write(value.encode() if isinstance(value, str) else value)
    path.chmod(mode)


def env_file(relative, values):
    # Quoted Compose values, never shell-sourced. Generated secrets are hexadecimal.
    if any("'" in str(v) or "\n" in str(v) or "\r" in str(v) for v in values.values()):
        raise RuntimeError("Paths/configuration must not contain quotes or newlines")
    write(relative, "".join(f"{k}='{v}'\n" for k, v in values.items()))


def example(path):
    values = {}
    for line in path.read_text().splitlines():
        if line and not line.startswith("#") and "=" in line:
            name, value = line.split("=", 1)
            values[name] = value.strip().strip('"').strip("'")
    return values


def grant(path, uid, access):
    run(["setfacl", "-m", f"u:{uid}:{access}", str(path)])


def certificate(directory, hostname):
    base = STATE / "inputs" / directory
    base.mkdir(parents=True, exist_ok=True, mode=0o700)
    key = base / "server.key"
    run(
        [
            "openssl",
            "genpkey",
            "-algorithm",
            "EC",
            "-pkeyopt",
            "ec_paramgen_curve:P-256",
            "-out",
            str(key),
        ]
    )
    key.chmod(0o600)
    csr = run(["openssl", "req", "-new", "-key", str(key), "-subj", "/CN=" + hostname])
    write(
        f"operator/{directory}.ext",
        f"subjectAltName=DNS:{hostname}\n"
        "basicConstraints=critical,CA:FALSE\nextendedKeyUsage=serverAuth\n"
        "keyUsage=critical,digitalSignature\n",
    )
    cert = run(
        [
            "openssl",
            "x509",
            "-req",
            "-CA",
            str(STATE / "inputs/public/ca.pem"),
            "-CAkey",
            str(STATE / "operator/ca.key"),
            "-set_serial",
            str(secrets.randbits(128)),
            "-days",
            "365",
            "-sha256",
            "-extfile",
            str(STATE / f"operator/{directory}.ext"),
        ],
        data=csr,
    )
    write(f"inputs/{directory}/server.crt", cert, 0o644)


def setup():
    if STATE.is_relative_to(REPO):
        raise RuntimeError("Keep generated state outside the repository")
    if STATE.exists():
        check()
        ensure_administration_inputs()
        import observability

        observability.ensure_inputs(sys.modules[__name__])
        print("Existing configuration preserved: " + str(STATE))
        return
    if any(c in str(STATE) for c in ["'", "\n", "\r"]):
        raise RuntimeError("State paths must not contain quotes or newlines")
    iam_port = os.environ.get("SD6_IAM_PORT", "19443")
    if (
        not iam_port.isascii()
        or not iam_port.isdecimal()
        or not 1024 <= int(iam_port) <= 65535
    ):
        raise RuntimeError("SD6_IAM_PORT must be an unprivileged TCP port")
    for name in ["openssl", "setfacl", "getfacl"]:
        if not shutil.which(name):
            raise RuntimeError("Missing prerequisite: " + name)
    uid_ranges = [
        tuple(map(int, row.split()))
        for row in Path("/proc/self/uid_map").read_text().splitlines()
    ]
    if not all(
        any(start <= uid < start + count for start, _, count in uid_ranges)
        for uid in [999, 1000, 1654]
    ):
        raise RuntimeError(
            "Host UID mapping must include 999, 1000 and 1654; run setup outside restricted user namespaces"
        )
    STATE.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    STATE.mkdir(mode=0o700)
    os.umask(0o077)
    write(
        "operator/README",
        "Private local development material. Back up with the associated volumes.\n",
    )
    ca_key = STATE / "operator/ca.key"
    run(
        [
            "openssl",
            "genpkey",
            "-algorithm",
            "EC",
            "-pkeyopt",
            "ec_paramgen_curve:P-256",
            "-out",
            str(ca_key),
        ]
    )
    ca_key.chmod(0o600)
    ca = run(
        [
            "openssl",
            "req",
            "-new",
            "-x509",
            "-key",
            str(ca_key),
            "-days",
            "365",
            "-subj",
            "/CN=SD6 local development CA",
            "-addext",
            "basicConstraints=critical,CA:TRUE",
            "-addext",
            "keyUsage=critical,keyCertSign,cRLSign",
        ]
    )
    write("inputs/public/ca.pem", ca, 0o644)
    write("inputs/valkey/ca.pem", ca, 0o644)
    write("inputs/search-broker/ca.pem", ca, 0o644)
    for directory, host in [
        ("postgres", "ocr-db"),
        ("valkey", "g5-broker"),
        ("keycloak", "keycloak"),
        ("acl", "acl"),
        ("worker", "ocr-service"),
        ("converters", "ocr-converters"),
        ("search-broker", "search-broker"),
        ("search-api", "search-api"),
    ]:
        certificate(directory, host)
    now = datetime.now(timezone.utc)
    stamp = lambda value: value.strftime("%Y-%m-%dT%H:%M:%SZ")
    entries = []
    for directory, principal, key_id, types in [
        ("acl", "paperless-acl", "sd6-local-acl-1", ["DocumentReceived"]),
        ("worker", "ocr-service", "sd6-local-worker-1", ["OcrCompleted", "OcrFailed"]),
    ]:
        key = STATE / "inputs" / directory / "event-signing.pem"
        key.parent.mkdir(exist_ok=True, mode=0o700)
        run(
            [
                "openssl",
                "genpkey",
                "-algorithm",
                "EC",
                "-pkeyopt",
                "ec_paramgen_curve:P-256",
                "-out",
                str(key),
            ]
        )
        key.chmod(0o600)
        public = run(["openssl", "pkey", "-in", str(key), "-pubout", "-outform", "DER"])
        entries.append(
            {
                "key_id": key_id,
                "principal": principal,
                "alg": "ES256",
                "public_key": base64.b64encode(public).decode(),
                "environment": "sd6-ocr-local",
                "event_types": types,
                "not_before": stamp(now - timedelta(days=1)),
                "not_after": stamp(now + timedelta(days=365)),
                "compromised": False,
            }
        )
    registry = json.dumps({"registry_version": 1, "keys": entries}, indent=2) + "\n"
    write("inputs/public/trust-registry.json", registry, 0o644)
    registry_digest = hashlib.sha256(registry.encode()).hexdigest()
    credentials = {
        n: secrets.token_hex(32)
        for n in [
            "admin",
            "runtime",
            "migrator",
            "iam-db",
            "django-oauth",
            "acl-oauth",
            "operator-oauth",
            "django-search-oauth",
            "acl-search-oauth",
            "acl-broker",
            "worker-broker",
            "search-indexer",
            "search-publisher",
        ]
    }
    for directory, credential in [("acl", "acl-broker"), ("worker", "worker-broker")]:
        write(f"inputs/{directory}/broker-password", credentials[credential])
    write("inputs/acl/policy-oauth-secret", credentials["acl-oauth"])
    write("inputs/postgres/admin-password", credentials["admin"])
    write(
        "inputs/postgres/postgresql.conf",
        "listen_addresses='*'\nport=5432\nssl=on\n"
        "ssl_min_protocol_version='TLSv1.2'\nssl_cert_file='/run/ocr-postgres/server.crt'\n"
        "ssl_key_file='/tmp/ocr-server.key'\nhba_file='/run/ocr-postgres/pg_hba.conf'\n"
        "password_encryption='scram-sha-256'\n",
        0o644,
    )
    write(
        "inputs/postgres/pg_hba.conf",
        "local all all trust\n"
        "hostssl ocr ocr_runtime,ocr_migrator 0.0.0.0/0 scram-sha-256\n"
        "hostssl ocr ocr_runtime,ocr_migrator ::/0 scram-sha-256\n"
        "host all all 0.0.0.0/0 reject\nhost all all ::/0 reject\n",
        0o644,
    )
    sql = "REVOKE ALL ON DATABASE ocr FROM PUBLIC;\n"
    for role in ["runtime", "migrator"]:
        sql += f"CREATE ROLE ocr_{role} LOGIN PASSWORD '{credentials[role]}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;\n"
        sql += f"GRANT CONNECT ON DATABASE ocr TO ocr_{role};\n"
    sql += "GRANT CREATE ON DATABASE ocr TO ocr_migrator;\nREVOKE CREATE ON SCHEMA public FROM PUBLIC;\n"
    write("inputs/postgres-init/10-roles.sql", sql)
    grant(STATE / "inputs/postgres-init", 999, "rx")
    grant(STATE / "inputs/postgres-init/10-roles.sql", 999, "r")
    # Public config/certificates only; passwords and key stay mode 0600.
    for folder in ["postgres", "valkey", "public", "search-broker"]:
        (STATE / "inputs" / folder).chmod(0o755)
    request, outcome, dead = (
        "sd6.ocr.local.requests",
        "sd6.ocr.local.outcomes",
        "sd6.ocr.local.worker-dead",
    )
    commands = "+ping +echo +hello +client|setname +client|setinfo"
    consume = "+xgroup|create +xreadgroup +xautoclaim +xpending +xack"
    acl_hash = hashlib.sha256(credentials["acl-broker"].encode()).hexdigest()
    worker_hash = hashlib.sha256(credentials["worker-broker"].encode()).hexdigest()
    write(
        "inputs/valkey/users.acl",
        "user default off\n"
        + f"user paperless_acl reset on #{acl_hash} resetchannels -@all {commands} (~{request} +xadd) (~{outcome} {consume})\n"
        + f"user ocr_worker reset on #{worker_hash} resetchannels -@all {commands} (~{outcome} ~{dead} +xadd) (~{request} {consume})\n",
    )
    write(
        "inputs/valkey/valkey.conf",
        "bind 0.0.0.0\nport 0\ntls-port 6379\ntls-auth-clients no\n"
        "tls-cert-file /run/ocr-valkey/server.crt\ntls-key-file /tmp/ocr-server.key\n"
        "tls-ca-cert-file /run/ocr-valkey/ca.pem\naclfile /tmp/ocr-users.acl\n"
        "dir /data\nappendonly yes\nappendfsync always\nmaxmemory-policy noeviction\n",
        0o644,
    )
    # Search indexing broker (US-55): same TLS-only shape, single stream,
    # static ACL (no SAVE ever rewrites the read-only mount). The indexer runs
    # Lua scripts (EVAL) over the stream plus control hashes
    # "<stream>:<group>:{attempts,dead,lost,replays}", hence the wildcard key
    # pattern and the script subcommands below.
    search_stream = "search.indexing.v1"
    indexer_reads = (
        "+eval +xgroup|create +xreadgroup +xautoclaim +xpending +xack "
        "+xrange +xadd +hget +hset +hdel +hexists +hlen"
    )
    publisher_writes = "+xadd +xgroup|create +xlen +xinfo +xpending"
    indexer_hash = hashlib.sha256(credentials["search-indexer"].encode()).hexdigest()
    publisher_hash = hashlib.sha256(credentials["search-publisher"].encode()).hexdigest()
    write(
        "inputs/search-broker/users.acl",
        "user default off\n"
        + f"user search_indexer reset on #{indexer_hash} resetchannels -@all {commands} (~{search_stream}* {indexer_reads})\n"
        + f"user search_publisher reset on #{publisher_hash} resetchannels -@all {commands} (~{search_stream} {publisher_writes})\n",
    )
    write(
        "inputs/search-broker/valkey.conf",
        "bind 0.0.0.0\nport 0\ntls-port 6379\ntls-auth-clients no\n"
        "tls-cert-file /run/search-broker/server.crt\ntls-key-file /run/search-broker-tls/server.key\n"
        "tls-ca-cert-file /run/search-broker/ca.pem\naclfile /run/search-broker-tls/users.acl\n"
        "dir /data\nappendonly yes\nappendfsync everysec\nmaxmemory-policy noeviction\n",
        0o644,
    )
    # Standard (not URL-safe) Base64: the API decodes exactly 44 chars / 32 bytes.
    pagination_key = base64.b64encode(secrets.token_bytes(32)).decode()
    env_file(
        "search.env",
        {
            "SEARCH_INDEXER_PASSWORD": credentials["search-indexer"],
            "CandidatePagination__Key": pagination_key,
        },
    )
    ocr = example(REPO / ".env.example")
    connection = lambda role: (
        f"Host=ocr-db;Port=5432;Database=ocr;Username=ocr_{role};Password={credentials[role]};"
        "SSL Mode=VerifyFull;Root Certificate=/run/ocr-public/ca.pem"
    )
    ocr.update(
        ConnectionStrings__OcrDb=connection("runtime"),
        Trust__RegistrySha256=registry_digest,
    )
    ocr = {k: v for k, v in ocr.items() if not k.startswith(("SD6_", "KEYCLOAK_"))}
    env_file("ocr.env", ocr)
    env_file(
        "migrator.env",
        {
            "ConnectionStrings__OcrDb": connection("migrator"),
            "Database__RuntimeRole": "ocr_runtime",
        },
    )
    env_file(
        "iam.env",
        {
            "KEYCLOAK_HTTPS_PORT": 18443,
            "KEYCLOAK_DB_PASSWORD": credentials["iam-db"],
            "KEYCLOAK_DJANGO_CLIENT_SECRET": credentials["django-oauth"],
            "KEYCLOAK_ACL_CLIENT_SECRET": credentials["acl-oauth"],
            "KEYCLOAK_OPERATOR_CLIENT_SECRET": credentials["operator-oauth"],
            "KEYCLOAK_DJANGO_SEARCH_SECRET": credentials["django-search-oauth"],
            "KEYCLOAK_ACL_SEARCH_SECRET": credentials["acl-search-oauth"],
            "KEYCLOAK_TLS_CERT_FILE": STATE / "inputs/keycloak/server.crt",
            "KEYCLOAK_TLS_KEY_FILE": STATE / "inputs/keycloak/server.key",
        },
    )
    (STATE / "artifacts").mkdir(mode=0o700)
    grant(STATE / "artifacts", 1654, "rwx")
    for directory, uid in [
        ("acl", 1654),
        ("worker", 1654),
        ("converters", 1654),
        ("keycloak", 1000),
        ("search-api", 1654),
    ]:
        base = STATE / "inputs" / directory
        grant(base, uid, "rx")
        for path in base.iterdir():
            grant(path, uid, "r")
    env_file(
        "compose.env",
        {
            "SD6_STATE": STATE,
            "SD6_DEV_STATE": STATE,  # Compatibility with eager nested interpolation.
            "SD6_IAM_PORT": iam_port,
            "SD6_LOCAL_INPUT_ROOT": STATE / "inputs",
            "SD6_LOCAL_ARTIFACT_ROOT": STATE / "artifacts",
            "SD6_OCR_ENV_FILE": STATE / "ocr.env",
            "SD6_MIGRATOR_ENV_FILE": STATE / "migrator.env",
            "SD6_CONVERTER_TLS_CERT_FILE": STATE / "inputs/converters/server.crt",
            "SD6_CONVERTER_TLS_KEY_FILE": STATE / "inputs/converters/server.key",
        },
    )
    write(
        "connector.json",
        json.dumps(
            {
                "version": 1,
                "state": str(STATE),
                "project": PROJECT,
                "registry_sha256": registry_digest,
                "django_client_secret": credentials["django-oauth"],
                "django_search_secret": credentials["django-search-oauth"],
                "acl_search_secret": credentials["acl-search-oauth"],
                "search_publisher_password": credentials["search-publisher"],
                "search_stream": "search.indexing.v1",
            },
            indent=2,
        )
        + "\n",
    )
    import observability

    observability.ensure_inputs(sys.modules[__name__])
    manifest = {
        str(p.relative_to(STATE)): hashlib.sha256(p.read_bytes()).hexdigest()
        for p in STATE.rglob("*")
        if p.is_file()
    }
    write(
        "ready.json",
        json.dumps(
            {"repository": str(REPO), "project": PROJECT, "files": manifest}, indent=2
        )
        + "\n",
    )
    print("Generated private Docker configuration: " + str(STATE))
    print("No repository .env, Docker resource or existing credential was changed.")


def check():
    marker = STATE / "ready.json"
    if not marker.is_file():
        raise RuntimeError(
            "Run setup.sh; partial state is preserved and requires manual inspection"
        )
    if STATE.stat().st_uid != os.getuid() or STATE.stat().st_mode & 0o077:
        raise RuntimeError(
            "Private state directory must be owned by this user and mode 0700"
        )
    migration = STATE / "project-migration.json"
    if migration.exists() and json.loads(migration.read_text()).get("phase") in {
        "pending",
        "restoring",
    }:
        raise RuntimeError(
            "Project metadata migration interrupted; use migrate-project.sh --rollback before operation"
        )
    record = json.loads(marker.read_text())
    if record.get("project", "sd6-ocr-dev") != PROJECT:
        raise RuntimeError(
            "State belongs to a different Compose project; preserve the recorded project identity"
        )
    if record["repository"] != str(REPO):
        raise RuntimeError(
            "State belongs to a different checkout; no resource operation allowed"
        )
    for relative, digest in record["files"].items():
        path = STATE / relative
        if (
            not path.is_file()
            or hashlib.sha256(path.read_bytes()).hexdigest() != digest
        ):
            raise RuntimeError(
                "Missing/changed generated input: "
                + relative
                + "; no automatic replacement"
            )
        if not relative.startswith("inputs/public/") and path.stat().st_mode & 0o007:
            # Certificates and non-secret PostgreSQL/broker configuration are public.
            public = path.name in {
                "server.crt",
                "ca.pem",
                "postgresql.conf",
                "pg_hba.conf",
                "valkey.conf",
            }
            if not public:
                raise RuntimeError(
                    "Private generated input allows other-user access: " + relative
                )
        if path.suffix == ".env" and path.stat().st_mode & 0o077:
            raise RuntimeError(
                "Private environment file must retain mode 0600: " + relative
            )
    # Keys with named runtime-user ACLs may have a read mask (mode 0640), but
    # the owning group must never receive that access.
    private_keys = list((STATE / "inputs").glob("*/server.key")) + list(
        (STATE / "inputs").glob("*/event-signing.pem")
    )
    for path in private_keys:
        acl = run(["getfacl", "-cp", "--numeric", str(path)]).decode()
        if "group::---" not in acl.splitlines() or "other::---" not in acl.splitlines():
            raise RuntimeError("Private key group/other permissions require review")
    for name in [
        "azure.env",
        "build/cloud-current.env",
        "build/cloud-image.env",
        "build/cloud-pins.env",
        "provider.json",
        "provider-transition.json",
    ]:
        path = STATE / name
        if path.exists() and (
            path.is_symlink()
            or path.stat().st_uid != os.getuid()
            or path.stat().st_mode & 0o077
        ):
            raise RuntimeError(
                "Private cloud configuration ownership/permissions require review: "
                + name
            )
    # Validate provider selection if present.
    selected_provider()
    if (STATE / "network-plan.json").exists() or (
        STATE / "network-plan.json"
    ).is_symlink():
        import network_configuration

        network_configuration.load_plan(SimpleNamespace(STATE=STATE, run=run))


def model(*, provider=None, recovery=None, local_only=False):
    check()
    command = (
        compose_without_azure
        if local_only
        else lambda *args: compose(*args, provider=provider, recovery=recovery)
    )
    config = json.loads(
        docker(
            *command("--profile", "migration", "config", "--format", "json"),
            provider=provider,
        )
    )
    for service in config["services"].values():
        for mount in service.get("volumes", []):
            if mount["type"] == "bind" and not Path(mount["source"]).exists():
                raise RuntimeError("Missing bind source; configuration withheld")
    expected = SERVICES + (SEARCH_SERVICES if search_enabled() else [])
    if set(config["services"]) != set(expected + ["ocr-migrate"]):
        raise RuntimeError("Unexpected service set")
    print(
        f"PASS: independent OCR Compose; {len(expected)} runtime services + explicit migrator; required inputs exist"
    )
    return config


def measured_pin(config):
    if (
        config["services"]["ocr-service"]["environment"]
        .get("Ocr__CloudEnabled", "false")
        .lower()
        == "true"
    ):
        import cloud_onboarding

        if (
            config["services"]["ocr-service"]["environment"]
            .get("AzureAdministration__Enabled", "false")
            .lower()
            != "true"
        ):
            cloud_onboarding.measured_pin(sys.modules[__name__], config)
    manifest = STATE / "build/multiformat-manifest.json"
    pin = config["services"]["ocr-service"]["environment"].get(
        "Engine__MultiformatManifestSha256", ""
    )
    if (
        not manifest.is_file()
        or hashlib.sha256(manifest.read_bytes()).hexdigest() != pin
    ):
        raise RuntimeError(
            "Missing or mismatched measured image manifest; run build.sh"
        )


def claim():
    if RESOURCE_PROJECT != PROJECT:
        from project_migration import verify_resources, verify_writers

        verify_resources(sys.modules[__name__], RESOURCE_PROJECT)
        verify_writers(sys.modules[__name__], RESOURCE_PROJECT, PROJECT)
    """Refuse foreign project resources instead of adopting them."""
    owned = STATE / "docker-owned"
    for kind in ["container", "volume", "network"]:
        listing = docker(
            "docker",
            kind,
            "ls",
            "-q",
            "--filter",
            "label=com.docker.compose.project=" + PROJECT,
        )
        if listing.strip() and not owned.is_file():
            raise RuntimeError(
                "Existing Compose project resources have no ownership marker; refusing adoption"
            )
        for identifier in listing.decode().split():
            field = ".Config.Labels" if kind == "container" else ".Labels"
            label = docker(
                "docker",
                kind,
                "inspect",
                "--format",
                "{{index " + field + ' "com.sd6.state"}}',
                identifier,
            )
            if label.decode().strip() != str(STATE):
                raise RuntimeError(
                    "Compose resource belongs to another state directory; refusing adoption"
                )
    if not owned.exists():
        write("docker-owned", str(REPO))


def ensure_administration_inputs():
    certificate_path = STATE / "inputs/worker/server.crt"
    key_path = STATE / "inputs/worker/server.key"
    if certificate_path.exists() != key_path.exists():
        raise RuntimeError(
            "Incomplete administrative TLS material; existing files preserved"
        )
    if not certificate_path.exists():
        certificate("worker", "ocr-service")
        grant(key_path, 1654, "r")
        grant(STATE / "inputs/worker", 1654, "rx")
    secret = STATE / "inputs/acl/policy-oauth-secret"
    if not secret.exists():
        write(
            "inputs/acl/policy-oauth-secret",
            example(STATE / "iam.env")["KEYCLOAK_ACL_CLIENT_SECRET"],
        )
        grant(secret, 1654, "r")
    import cloud_onboarding

    cloud_onboarding.validate_private(
        sys.modules[__name__], key_path, transport="r--", require_transport=True
    )
    cloud_onboarding.validate_private(
        sys.modules[__name__], secret, transport="r--", require_transport=True
    )
    if certificate_path.is_symlink() or not certificate_path.is_file():
        raise RuntimeError("Administrative TLS certificate must be an ordinary file")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "action",
        choices=[
            "setup",
            "prepare-policy-probe",
            "config",
            "build",
            "up",
            "status",
            "logs",
            "stop",
            "paths",
            "project",
            "pause-submissions",
            "stop-apps",
        ],
    )
    args = parser.parse_args()
    if args.action == "prepare-policy-probe":
        import provider_selection

        provider_selection.prepare_policy_probe(sys.modules[__name__])
        return
    if args.action == "setup":
        setup()
        return
    if args.action == "paths":
        print(STATE)
        return
    if args.action == "project":
        print(PROJECT)
        return
    if args.action == "build":
        check()
        (STATE / "build").mkdir(exist_ok=True, mode=0o700)
    if args.action == "stop-apps":
        check()
        claim()
        import provider_selection

        provider_selection.stop_applications(sys.modules[__name__])
        return
    if args.action == "pause-submissions":
        check()
        import provider_selection

        provider_selection.pause_runtime_submissions(sys.modules[__name__])
        return
    if args.action == "up":
        check()
        ensure_administration_inputs()
        claim()
        import network_configuration

        network_configuration.ensure(sys.modules[__name__])
    config = model(local_only=True) if args.action == "build" else model()
    if args.action == "config":
        return
    claim()
    if args.action == "build":
        docker(
            *compose_without_azure(
                "--profile", "migration", "build", "ocr-service", "ocr-migrate"
            ),
            show=True,
        )
        docker(
            "docker",
            "buildx",
            "build",
            "--provenance=false",
            "--target",
            "multiformat-manifests",
            "--output",
            "type=local,dest=" + str(STATE / "build"),
            "-f",
            str(REPO / "Dockerfile"),
            str(REPO),
            show=True,
        )
        docker(
            *compose_without_azure(
                "pull",
                "--policy",
                "missing",
                "postgres",
                "keycloak",
                "ocr-db",
                "g5-broker",
                "tika",
                "gotenberg",
            ),
            show=True,
        )
        if search_enabled():
            search_repo = REPO.parent / "search-service"
            for required in ["Dockerfile", "docker/elasticsearch/Dockerfile"]:
                if not (search_repo / required).is_file():
                    raise RuntimeError(
                        "Search sibling checkout missing; clone search-service next to this repository"
                    )
            docker(
                *compose_without_azure(
                    "pull", "--policy", "missing", "search-broker"
                ),
                show=True,
            )
            docker(
                *compose_without_azure("build", "search-api", "elasticsearch"),
                show=True,
            )
        measured_pin(model(local_only=True))
        print("Build complete; measured provider pin exported. No stack started.")
    elif args.action == "up":
        if (
            not (STATE / "build/deployment-pins.env").is_file()
            and not (STATE / "build/cloud-pins.env").is_file()
        ):
            raise RuntimeError("Run build.sh once before up.sh")
        measured_pin(config)
        if (STATE / "provider-transition.json").exists():
            raise RuntimeError(
                "Incomplete provider transition; rerun the selection command"
            )
        import provider_selection

        provider_selection.verify_application_update(sys.modules[__name__], config)
        with socket.socket() as probe:
            # Existing owned containers can already hold this port; Compose keeps them.
            existing = docker(*compose("ps", "-q", "keycloak")).strip()
            if not existing:
                port = config["services"]["keycloak"]["ports"][0]
                probe.bind((port.get("host_ip", "127.0.0.1"), int(port["published"])))
        docker(
            *compose(
                "up",
                "-d",
                "--no-recreate",
                "--no-build",
                "--pull",
                "never",
                "--wait",
                "postgres",
                "keycloak",
                "ocr-db",
                "g5-broker",
            ),
            show=True,
        )
        import iam_configuration

        try:
            iam_configuration.verify(sys.modules[__name__])
        except RuntimeError:
            raise RuntimeError(
                "Azure IAM scopes are unavailable. Existing realms need the additive upgrade: "
                "./scripts/docker/upgrade-iam.sh --admin-token-file /absolute/private/operator-token. "
                "Use an authorized Keycloak administrator token; do not reset the realm."
            ) from None
        docker(
            *compose(
                "--profile",
                "migration",
                "run",
                "--rm",
                "--no-deps",
                "--pull",
                "never",
                "ocr-migrate",
            ),
            show=True,
        )
        # Stateful base services and conversion dependencies keep their existing
        # containers. The two stateless application containers are force-recreated
        # so they always
        # run the freshly built unified image that build.sh re-tags as
        # the project-scoped OCR image. Without this, --no-recreate would leave the
        # previous containers on a stale image that predates the cloud Python runtime,
        # Java/veraPDF and /app/deployment/gateway.py.
        docker(
            *compose(
                "up",
                "-d",
                "--no-recreate",
                "--no-build",
                "--pull",
                "never",
                "--wait",
                "tika",
                "gotenberg",
            ),
            show=True,
        )
        docker(
            *compose(
                "up",
                "-d",
                "--no-deps",
                "--force-recreate",
                "--no-build",
                "--pull",
                "never",
                "--wait",
                "ocr-converters",
                "ocr-service",
            ),
            show=True,
        )
        if search_enabled():
            docker(
                *compose(
                    "up",
                    "-d",
                    "--no-recreate",
                    "--no-build",
                    "--pull",
                    "never",
                    "--wait",
                    "search-broker",
                    "elasticsearch",
                ),
                show=True,
            )
            docker(
                *compose(
                    "--profile",
                    "search-init",
                    "run",
                    "--rm",
                    "--no-deps",
                    "--pull",
                    "never",
                    "search-init",
                ),
                show=True,
            )
            docker(
                *compose(
                    "up",
                    "-d",
                    "--no-deps",
                    "--force-recreate",
                    "--no-build",
                    "--pull",
                    "never",
                    "--wait",
                    "search-api",
                ),
                show=True,
            )
        import observability

        observability.up(sys.modules[__name__])
        print(
            "OCR stack started. Use status.sh; signed standalone verification is independent of optional Paperless integration."
        )
    elif args.action == "status":
        measured_pin(config)
        if (STATE / "provider-transition.json").exists():
            raise RuntimeError(
                "Incomplete historical provider transition requires reviewed recovery before startup"
            )
        worker = docker(*compose("ps", "-q", "ocr-service")).decode().strip()
        if worker:
            actual = (
                docker("docker", "inspect", "--format", "{{.Image}}", worker)
                .decode()
                .strip()
            )
            import cloud_onboarding

            if actual != cloud_onboarding.resolve_image_id(
                sys.modules[__name__], config["services"]["ocr-service"]["image"]
            ):
                raise RuntimeError(
                    "Running worker uses a stale image; perform the coordinated application update"
                )
            provider = (
                docker(
                    "docker",
                    "exec",
                    worker,
                    "/opt/ocr/bin/python",
                    "-I",
                    "-B",
                    "-c",
                    "import os;print(os.environ.get('Ocr__Provider','local'))",
                )
                .decode()
                .strip()
            )
            if provider != config["services"]["ocr-service"].get("environment", {}).get(
                "Ocr__Provider", "local"
            ):
                raise RuntimeError(
                    "Running worker provider differs from resolved deployment configuration; recreate the application"
                )
        docker(*compose("ps", "--all"), show=True)
        expected = SERVICES + (SEARCH_SERVICES if search_enabled() else [])
        for name in expected:
            cid = docker(*compose("ps", "-q", name)).decode().strip()
            if not cid:
                raise RuntimeError("Service not running: " + name)
            state = json.loads(
                docker("docker", "inspect", "--format", "{{json .State}}", cid)
            )
            if (
                not state["Running"]
                or state.get("Health", {}).get("Status", "healthy") != "healthy"
            ):
                raise RuntimeError("Service not ready: " + name)
        if selected_provider() == "azure-document-intelligence":
            import cloud_onboarding

            cloud_onboarding.validate_runtime(sys.modules[__name__])
            try:
                docker(
                    *compose(
                        "exec",
                        "-T",
                        "ocr-service",
                        "dotnet",
                        "OcrService.Api.dll",
                        "--probe-readiness",
                    )
                )
            except RuntimeError:
                print(
                    "PASS: container health; Azure readiness unavailable while paused/unverified. No Azure health request sent."
                )
                return
        else:
            docker(
                *compose(
                    "exec",
                    "-T",
                    "ocr-service",
                    "/opt/ocr/bin/python",
                    "-I",
                    "-B",
                    "-c",
                    "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8080/health/ready',timeout=8).close()",
                )
            )
        print(
            "PASS: runtime/readiness checks. OCR execution and canonical receipt application are separate E2E checks."
        )
        import observability

        observability.status(sys.modules[__name__])
    elif args.action == "logs":
        docker(
            *compose(
                "logs",
                "--tail",
                "100",
                "ocr-service",
                "ocr-db",
                "keycloak",
                "ocr-converters",
            ),
            show=True,
        )
    elif args.action == "stop":
        import observability

        observability.stop(sys.modules[__name__])
        docker(*compose("stop"), show=True)
        print("Stopped; containers, networks, volumes and credentials retained.")


if __name__ == "__main__":
    try:
        if len(sys.argv) > 1 and sys.argv[1] in {"paths", "project", "--help", "-h"}:
            main()
        else:
            with locked(STATE, REPO):
                main()
    except RuntimeError as error:
        print("FAILED: " + str(error), file=sys.stderr)
        sys.exit(1)
    except (OSError, ValueError, KeyError):
        # Exceptions from subprocess/OpenSSL may contain paths or private arguments.
        print(
            "FAILED: onboarding operation could not complete; no credentials printed.",
            file=sys.stderr,
        )
        sys.exit(1)
