#!/usr/bin/env python3
"""Independent local OCR provisioning. Secret handling is a Critical-review draft."""
import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import socket
import subprocess
import sys
from datetime import datetime, timedelta, timezone

REPO = Path(__file__).resolve().parents[2]
identity = hashlib.sha256(str(REPO).encode()).hexdigest()[:12]
CLOUD = "--cloud" in sys.argv
CLOUD_CONFIG = Path(os.environ.get("XDG_CONFIG_HOME", str(Path.home() / ".config"))) / "sd6-azure"
CLOUD_SELECTION = CLOUD_CONFIG / ("environment-" + identity + ".json")
state_root = Path(os.environ.get("XDG_STATE_HOME", str(Path.home() / ".local/state"))) / "sd6"
cloud_state = state_root / ("ocr-cloud-" + identity)
if CLOUD:
    if CLOUD_SELECTION.is_file():
        cloud_state = Path(json.loads(CLOUD_SELECTION.read_text())["state"])
    elif (state_root / "ocr-azure-qualification/ready.json").is_file():
        previous = state_root / "ocr-azure-qualification"
        if json.loads((previous / "ready.json").read_text())["repository"] == str(REPO):
            cloud_state = previous
STATE = Path(os.environ.get("SD6_OCR_DEV_STATE", str(
    cloud_state if CLOUD else state_root / ("ocr-" + identity)))).expanduser().resolve()
PROJECT = ("sd6-ocr-cloud-" + hashlib.sha256(str(STATE).encode()).hexdigest()[:12]
           if CLOUD or (STATE / "azure.env").is_file() else "sd6-ocr-dev")
FILES = ["compose.iam.yaml", "compose.ocr-runtime.yaml", "compose.ocr-dev.yaml"]
SERVICES = ["postgres", "keycloak", "ocr-db", "g5-broker", "tika", "gotenberg",
            "ocr-converters", "ocr-service"]


def run(args, *, data=None, show=False):
    result = subprocess.run(args, input=data, capture_output=True)
    if result.returncode:
        raise RuntimeError("Command failed: " + Path(args[0]).name +
                           " (private output suppressed; use the documented service logs)")
    if show:
        sys.stdout.buffer.write(result.stdout)
    return result.stdout


def environment():
    # Do not let unrelated exported application/Compose settings override generated inputs.
    allowed = {"PATH", "HOME", "DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_CONFIG",
               "XDG_RUNTIME_DIR", "SSH_AUTH_SOCK", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY"}
    result = {k: v for k, v in os.environ.items() if k in allowed}
    result.update(BUILDX_GIT_INFO="false", BUILDX_GIT_CHECK_DIRTY="false",
                  BUILDX_GIT_LABELS="false", BUILDX_NO_DEFAULT_ATTESTATIONS="1",
                  COMPOSE_REMOVE_ORPHANS="false")
    return result


def compose(*args):
    command = ["docker", "compose", "--env-file", str(STATE / "compose.env"),
               "--env-file", str(STATE / "ocr.env"), "--env-file", str(STATE / "iam.env")]
    if (STATE / "build/deployment-pins.env").is_file():
        command += ["--env-file", str(STATE / "build/deployment-pins.env")]
    cloud = (STATE / "azure.env").is_file()
    if cloud:
        command += ["--env-file", str(STATE / "azure.env")]
        if (STATE / "cloud-deployment.env").is_file():
            command += ["--env-file", str(STATE / "cloud-deployment.env")]
        if (STATE / "build/cloud-image.env").is_file():
            command += ["--env-file", str(STATE / "build/cloud-image.env")]
        if (STATE / "build/cloud-pins.env").is_file():
            command += ["--env-file", str(STATE / "build/cloud-pins.env")]
    command += ["-p", PROJECT]
    for filename in FILES:
        command += ["-f", str(REPO / "docker/compose" / filename)]
    if cloud:
        command += ["-f", str(REPO / "docker/compose/compose.azure-ocr.yaml")]
        if (STATE / "cloud-networks.json").is_file():
            command += ["-f", str(STATE / "cloud-networks.json")]
    return command + list(args)


def docker(*args, show=False):
    result = subprocess.run(args, env=environment(), capture_output=True)
    if result.returncode:
        raise RuntimeError("Docker operation failed (resolved configuration and private output suppressed)")
    if show:
        # Generated passwords are 256-bit hexadecimal values. Redact them even
        # if a dependency unexpectedly includes one in its container logs.
        sys.stdout.buffer.write(re.sub(rb"(?<![a-fA-F0-9])[a-fA-F0-9]{64}(?![a-fA-F0-9])",
                                      b"[redacted-256-bit-value]", result.stdout))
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
    run(["openssl", "genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:P-256",
         "-out", str(key)])
    key.chmod(0o600)
    csr = run(["openssl", "req", "-new", "-key", str(key), "-subj", "/CN=" + hostname])
    write(f"operator/{directory}.ext", f"subjectAltName=DNS:{hostname}\n"
          "basicConstraints=critical,CA:FALSE\nextendedKeyUsage=serverAuth\n"
          "keyUsage=critical,digitalSignature\n")
    cert = run(["openssl", "x509", "-req", "-CA", str(STATE / "inputs/public/ca.pem"),
                "-CAkey", str(STATE / "operator/ca.key"), "-set_serial", str(secrets.randbits(128)),
                "-days", "365", "-sha256", "-extfile", str(STATE / f"operator/{directory}.ext")], data=csr)
    write(f"inputs/{directory}/server.crt", cert, 0o644)


def setup():
    if STATE.is_relative_to(REPO):
        raise RuntimeError("Keep generated state outside the repository")
    if STATE.exists():
        check()
        print("Existing configuration preserved: " + str(STATE))
        return
    if any(c in str(STATE) for c in ["'", "\n", "\r"]):
        raise RuntimeError("State paths must not contain quotes or newlines")
    for name in ["openssl", "setfacl", "getfacl"]:
        if not shutil.which(name):
            raise RuntimeError("Missing prerequisite: " + name)
    uid_ranges = [tuple(map(int, row.split())) for row in Path("/proc/self/uid_map").read_text().splitlines()]
    if not all(any(start <= uid < start + count for start, _, count in uid_ranges) for uid in [999, 1000, 1654]):
        raise RuntimeError("Host UID mapping must include 999, 1000 and 1654; run setup outside restricted user namespaces")
    STATE.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    STATE.mkdir(mode=0o700)
    os.umask(0o077)
    write("operator/README", "Private local development material. Back up with the associated volumes.\n")
    ca_key = STATE / "operator/ca.key"
    run(["openssl", "genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:P-256", "-out", str(ca_key)])
    ca_key.chmod(0o600)
    ca = run(["openssl", "req", "-new", "-x509", "-key", str(ca_key), "-days", "365",
              "-subj", "/CN=SD6 local development CA", "-addext", "basicConstraints=critical,CA:TRUE",
              "-addext", "keyUsage=critical,keyCertSign,cRLSign"])
    write("inputs/public/ca.pem", ca, 0o644)
    write("inputs/valkey/ca.pem", ca, 0o644)
    for directory, host in [("postgres", "ocr-db"), ("valkey", "g5-broker"),
                            ("keycloak", "keycloak"), ("acl", "acl"), ("converters", "ocr-converters")]:
        certificate(directory, host)
    now = datetime.now(timezone.utc)
    stamp = lambda value: value.strftime("%Y-%m-%dT%H:%M:%SZ")
    entries = []
    for directory, principal, key_id, types in [
        ("acl", "paperless-acl", "sd6-local-acl-1", ["DocumentReceived"]),
        ("worker", "ocr-service", "sd6-local-worker-1", ["OcrCompleted", "OcrFailed"])]:
        key = STATE / "inputs" / directory / "event-signing.pem"
        key.parent.mkdir(exist_ok=True, mode=0o700)
        run(["openssl", "genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:P-256", "-out", str(key)])
        key.chmod(0o600)
        public = run(["openssl", "pkey", "-in", str(key), "-pubout", "-outform", "DER"])
        entries.append(dict(key_id=key_id, principal=principal, alg="ES256", public_key=base64.b64encode(public).decode(),
                            environment="sd6-ocr-local", event_types=types, not_before=stamp(now-timedelta(days=1)),
                            not_after=stamp(now+timedelta(days=365)), compromised=False))
    registry = json.dumps(dict(registry_version=1, keys=entries), indent=2) + "\n"
    write("inputs/public/trust-registry.json", registry, 0o644)
    registry_digest = hashlib.sha256(registry.encode()).hexdigest()
    credentials = {n: secrets.token_hex(32) for n in
                   ["admin", "runtime", "migrator", "iam-db", "django-oauth", "acl-oauth", "operator-oauth", "acl-broker", "worker-broker"]}
    for directory, credential in [("acl", "acl-broker"), ("worker", "worker-broker")]:
        write(f"inputs/{directory}/broker-password", credentials[credential])
    write("inputs/postgres/admin-password", credentials["admin"])
    write("inputs/postgres/postgresql.conf", "listen_addresses='*'\nport=5432\nssl=on\n"
          "ssl_min_protocol_version='TLSv1.2'\nssl_cert_file='/run/ocr-postgres/server.crt'\n"
          "ssl_key_file='/tmp/ocr-server.key'\nhba_file='/run/ocr-postgres/pg_hba.conf'\n"
          "password_encryption='scram-sha-256'\n", 0o644)
    write("inputs/postgres/pg_hba.conf", "local all all trust\n"
          "hostssl ocr ocr_runtime,ocr_migrator 0.0.0.0/0 scram-sha-256\n"
          "hostssl ocr ocr_runtime,ocr_migrator ::/0 scram-sha-256\n"
          "host all all 0.0.0.0/0 reject\nhost all all ::/0 reject\n", 0o644)
    sql = "REVOKE ALL ON DATABASE ocr FROM PUBLIC;\n"
    for role in ["runtime", "migrator"]:
        sql += f"CREATE ROLE ocr_{role} LOGIN PASSWORD '{credentials[role]}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;\n"
        sql += f"GRANT CONNECT ON DATABASE ocr TO ocr_{role};\n"
    sql += "GRANT CREATE ON DATABASE ocr TO ocr_migrator;\nREVOKE CREATE ON SCHEMA public FROM PUBLIC;\n"
    write("inputs/postgres-init/10-roles.sql", sql)
    grant(STATE / "inputs/postgres-init", 999, "rx")
    grant(STATE / "inputs/postgres-init/10-roles.sql", 999, "r")
    # Public config/certificates only; passwords and key stay mode 0600.
    for folder in ["postgres", "valkey", "public"]:
        (STATE / "inputs" / folder).chmod(0o755)
    request, outcome, dead = "sd6.ocr.local.requests", "sd6.ocr.local.outcomes", "sd6.ocr.local.worker-dead"
    commands = "+ping +echo +hello +client|setname +client|setinfo"
    consume = "+xgroup|create +xreadgroup +xautoclaim +xpending +xack"
    acl_hash = hashlib.sha256(credentials["acl-broker"].encode()).hexdigest()
    worker_hash = hashlib.sha256(credentials["worker-broker"].encode()).hexdigest()
    write("inputs/valkey/users.acl", "user default off\n" +
          f"user paperless_acl reset on #{acl_hash} resetchannels -@all {commands} (~{request} +xadd) (~{outcome} {consume})\n" +
          f"user ocr_worker reset on #{worker_hash} resetchannels -@all {commands} (~{outcome} ~{dead} +xadd) (~{request} {consume})\n")
    write("inputs/valkey/valkey.conf", "bind 0.0.0.0\nport 0\ntls-port 6379\ntls-auth-clients no\n"
          "tls-cert-file /run/ocr-valkey/server.crt\ntls-key-file /tmp/ocr-server.key\n"
          "tls-ca-cert-file /run/ocr-valkey/ca.pem\naclfile /tmp/ocr-users.acl\n"
          "dir /data\nappendonly yes\nappendfsync always\nmaxmemory-policy noeviction\n", 0o644)
    ocr = example(REPO / ".env.example")
    connection = lambda role: (f"Host=ocr-db;Port=5432;Database=ocr;Username=ocr_{role};Password={credentials[role]};"
                               "SSL Mode=VerifyFull;Root Certificate=/run/ocr-public/ca.pem")
    ocr.update(ConnectionStrings__OcrDb=connection("runtime"), Trust__RegistrySha256=registry_digest)
    ocr = {k: v for k, v in ocr.items() if not k.startswith(("SD6_", "KEYCLOAK_"))}
    env_file("ocr.env", ocr)
    env_file("migrator.env", dict(ConnectionStrings__OcrDb=connection("migrator"), Database__RuntimeRole="ocr_runtime"))
    env_file("iam.env", dict(KEYCLOAK_HTTPS_PORT=18443, KEYCLOAK_DB_PASSWORD=credentials["iam-db"],
        KEYCLOAK_DJANGO_CLIENT_SECRET=credentials["django-oauth"], KEYCLOAK_ACL_CLIENT_SECRET=credentials["acl-oauth"],
        KEYCLOAK_OPERATOR_CLIENT_SECRET=credentials["operator-oauth"],
        KEYCLOAK_TLS_CERT_FILE=STATE/"inputs/keycloak/server.crt", KEYCLOAK_TLS_KEY_FILE=STATE/"inputs/keycloak/server.key"))
    (STATE / "artifacts").mkdir(mode=0o700)
    grant(STATE / "artifacts", 1654, "rwx")
    for directory, uid in [("acl", 1654), ("worker", 1654), ("converters", 1654), ("keycloak", 1000)]:
        base = STATE / "inputs" / directory
        grant(base, uid, "rx")
        for path in base.iterdir():
            grant(path, uid, "r")
    env_file("compose.env", dict(SD6_DEV_STATE=STATE, SD6_LOCAL_INPUT_ROOT=STATE/"inputs", SD6_LOCAL_ARTIFACT_ROOT=STATE/"artifacts",
        SD6_OCR_ENV_FILE=STATE/"ocr.env", SD6_MIGRATOR_ENV_FILE=STATE/"migrator.env",
        SD6_CONVERTER_TLS_CERT_FILE=STATE/"inputs/converters/server.crt", SD6_CONVERTER_TLS_KEY_FILE=STATE/"inputs/converters/server.key"))
    write("connector.json", json.dumps(dict(version=1, state=str(STATE), project=PROJECT, registry_sha256=registry_digest,
          django_client_secret=credentials["django-oauth"]), indent=2)+"\n")
    manifest = {str(p.relative_to(STATE)): hashlib.sha256(p.read_bytes()).hexdigest()
                for p in STATE.rglob("*") if p.is_file()}
    write("ready.json", json.dumps(dict(repository=str(REPO), files=manifest), indent=2)+"\n")
    print("Generated private development configuration: " + str(STATE))
    print("No repository .env, Docker resource or existing credential was changed.")


def check():
    marker = STATE / "ready.json"
    if not marker.is_file():
        raise RuntimeError("Run setup.sh; partial state is preserved and requires manual inspection")
    if STATE.stat().st_uid != os.getuid() or STATE.stat().st_mode & 0o077:
        raise RuntimeError("Private state directory must be owned by this user and mode 0700")
    record = json.loads(marker.read_text())
    if record["repository"] != str(REPO):
        raise RuntimeError("State belongs to a different checkout; no resource operation allowed")
    for relative, digest in record["files"].items():
        path = STATE / relative
        if not path.is_file() or hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            raise RuntimeError("Missing/changed generated input: " + relative + "; no automatic replacement")
        if not relative.startswith("inputs/public/") and path.stat().st_mode & 0o007:
            # Certificates and non-secret PostgreSQL/broker configuration are public.
            public = path.name in {"server.crt", "ca.pem", "postgresql.conf", "pg_hba.conf", "valkey.conf"}
            if not public:
                raise RuntimeError("Private generated input allows other-user access: " + relative)
        if path.suffix == ".env" and path.stat().st_mode & 0o077:
            raise RuntimeError("Private environment file must retain mode 0600: " + relative)
    # Keys with named runtime-user ACLs may have a read mask (mode 0640), but
    # the owning group must never receive that access.
    private_keys = list((STATE / "inputs").glob("*/server.key")) + list((STATE / "inputs").glob("*/event-signing.pem"))
    for path in private_keys:
        acl = run(["getfacl", "-cp", "--numeric", str(path)]).decode()
        if "group::---" not in acl.splitlines() or "other::---" not in acl.splitlines():
            raise RuntimeError("Private key group/other permissions require review")
    for name in ["azure.env", "cloud-deployment.env", "build/cloud-image.env", "build/cloud-pins.env", "cloud-networks.json"]:
        path = STATE / name
        if path.exists() and (path.is_symlink() or path.stat().st_uid != os.getuid() or path.stat().st_mode & 0o077):
            raise RuntimeError("Private cloud configuration ownership/permissions require review: " + name)


def model():
    check()
    config = json.loads(docker(*compose("--profile", "migration", "config", "--format", "json")))
    for service in config["services"].values():
        for mount in service.get("volumes", []):
            if mount["type"] == "bind" and not Path(mount["source"]).exists():
                raise RuntimeError("Missing bind source; configuration withheld")
    if set(config["services"]) != set(SERVICES + ["ocr-migrate"]):
        raise RuntimeError("Unexpected service set")
    print("PASS: independent OCR Compose; 8 runtime services + explicit migrator; required inputs exist")
    return config


def measured_pin(config):
    if (STATE / "azure.env").is_file():
        import cloud_onboarding
        return cloud_onboarding.measured_pin(sys.modules[__name__], config)
    manifest = STATE / "build/multiformat-manifest.json"
    pin = config["services"]["ocr-service"]["environment"].get("Engine__MultiformatManifestSha256", "")
    if not manifest.is_file() or hashlib.sha256(manifest.read_bytes()).hexdigest() != pin:
        raise RuntimeError("Missing or mismatched measured image manifest; run build.sh")


def claim():
    """Refuse foreign project resources instead of adopting them."""
    owned = STATE / "docker-owned"
    for kind in ["container", "volume", "network"]:
        listing = docker("docker", kind, "ls", "-q", "--filter", "label=com.docker.compose.project="+PROJECT)
        if listing.strip() and not owned.is_file():
            raise RuntimeError("Existing development project resources have no ownership marker; refusing adoption")
        for identifier in listing.decode().split():
            field = ".Config.Labels" if kind == "container" else ".Labels"
            label = docker("docker", kind, "inspect", "--format", '{{index '+field+' "com.sd6.state"}}', identifier)
            if label.decode().strip() != str(STATE):
                raise RuntimeError("Development resource belongs to another state directory; refusing adoption")
    if not owned.exists():
        write("docker-owned", str(REPO))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["setup", "setup-cloud", "azure-config", "config", "build", "up", "status", "logs", "stop", "paths", "project", "resume-submissions", "pause-submissions"])
    parser.add_argument("--settings")
    parser.add_argument("--cloud", action="store_true")
    parser.add_argument("--image", help="Reuse an existing cloud image by immutable image ID")
    args = parser.parse_args()
    if args.action == "setup-cloud":
        import cloud_onboarding
        cloud_onboarding.setup_cloud(sys.modules[__name__], args.settings)
        return
    if args.action == "setup":
        setup(); return
    if args.action == "paths":
        print(STATE); return
    if args.action == "project":
        print(PROJECT); return
    if args.action == "azure-config":
        if not args.settings:
            raise RuntimeError("azure-config requires --settings pointing to a nonsecret JSON settings file")
        import cloud_onboarding
        cloud_onboarding.configure(sys.modules[__name__], args.settings)
        return
    if args.action == "build":
        check()
        (STATE / "build").mkdir(exist_ok=True, mode=0o700)
    config = model()
    if args.action == "config":
        return
    claim()
    if args.action in {"resume-submissions", "pause-submissions"}:
        import cloud_onboarding
        cloud_onboarding.submissions(sys.modules[__name__], config, args.action == "pause-submissions")
        return
    if args.action == "build":
        if (STATE / "azure.env").is_file():
            import cloud_onboarding
            cloud_onboarding.prepare_image(sys.modules[__name__], args.image)
            docker(*compose("--profile", "migration", "build", "ocr-migrate"), show=True)
            cloud_onboarding.measure(sys.modules[__name__])
        else:
            if args.image:
                raise RuntimeError("--image is only supported for cloud builds")
            docker(*compose("--profile", "migration", "build", "ocr-service", "ocr-migrate"), show=True)
            docker("docker", "buildx", "build", "--provenance=false", "--target", "multiformat-manifests",
                   "--output", "type=local,dest="+str(STATE/"build"), "-f", str(REPO/"Dockerfile"), str(REPO), show=True)
        docker(*compose("pull", "postgres", "keycloak", "ocr-db", "g5-broker", "tika", "gotenberg"), show=True)
        measured_pin(model())
        print("Build complete; measured provider pin exported. No stack started.")
    elif args.action == "up":
        if not (STATE/"build/deployment-pins.env").is_file() and not (STATE/"build/cloud-pins.env").is_file():
            raise RuntimeError("Run build.sh once before up.sh")
        measured_pin(config)
        with socket.socket() as probe:
            # Existing owned containers can already hold this port; Compose keeps them.
            existing = docker(*compose("ps", "-q", "keycloak")).strip()
            if not existing:
                port = config["services"]["keycloak"]["ports"][0]
                probe.bind((port.get("host_ip", "127.0.0.1"), int(port["published"])))
        docker(*compose("up", "-d", "--no-recreate", "--no-build", "--pull", "never", "--wait",
                        "postgres", "keycloak", "ocr-db", "g5-broker"), show=True)
        docker(*compose("--profile", "migration", "run", "--rm", "--no-deps", "--pull", "never", "ocr-migrate"), show=True)
        docker(*compose("up", "-d", "--no-recreate", "--no-build", "--pull", "never", "--wait", *SERVICES), show=True)
        print("OCR stack started. Use status.sh; signed standalone verification is independent of optional Paperless integration.")
    elif args.action == "status":
        measured_pin(config)
        docker(*compose("ps", "--all"), show=True)
        for name in SERVICES:
            cid = docker(*compose("ps", "-q", name)).decode().strip()
            if not cid:
                raise RuntimeError("Service not running: " + name)
            state = json.loads(docker("docker", "inspect", "--format", "{{json .State}}", cid))
            if not state["Running"] or state.get("Health", {}).get("Status", "healthy") != "healthy":
                raise RuntimeError("Service not ready: " + name)
        if (STATE / "azure.env").is_file():
            import cloud_onboarding
            cloud_onboarding.validate_runtime(sys.modules[__name__])
            try:
                docker(*compose("exec", "-T", "ocr-service", "dotnet", "OcrService.Api.dll", "--probe-readiness"))
            except RuntimeError:
                print("PASS: container health; Azure readiness unavailable while paused/unverified. No Azure health request sent.")
                return
        else:
            docker(*compose("exec", "-T", "ocr-service", "/opt/ocr/bin/python", "-I", "-B", "-c",
                   "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8080/health/ready',timeout=8).close()"))
        print("PASS: runtime/readiness checks. OCR execution and canonical receipt application are separate E2E checks.")
    elif args.action == "logs":
        docker(*compose("logs", "--tail", "100", "ocr-service", "ocr-db", "keycloak", "ocr-converters"), show=True)
    elif args.action == "stop":
        docker(*compose("stop"), show=True)
        print("Stopped; containers, networks, volumes and credentials retained.")


if __name__ == "__main__":
    try:
        main()
    except RuntimeError as error:
        print("FAILED: "+str(error), file=sys.stderr)
        sys.exit(1)
    except (OSError, ValueError, KeyError):
        # Exceptions from subprocess/OpenSSL may contain paths or private arguments.
        print("FAILED: onboarding operation could not complete; no credentials printed.", file=sys.stderr)
        sys.exit(1)
