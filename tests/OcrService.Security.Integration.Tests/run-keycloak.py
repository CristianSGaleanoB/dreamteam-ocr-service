"""Disposable real-Keycloak lane for SVC-6 diagnostics (test-only realms, synthetic data).

Creates its own internal network and Keycloak container, runs the security integration
project from a scratch copy with an offline restore, requires a minimum number of passed
cases (no skips), removes every owned resource and verifies pre-existing containers are
unchanged. Generated secrets never leave the private temporary directory or the logs.
"""

import argparse
import json
import os
import shutil
import subprocess
import tempfile
import time
import urllib.request
import uuid
import xml.etree.ElementTree as ET
from pathlib import Path

IMAGE = "quay.io/keycloak/keycloak:26.8.1"
PROJECT = "tests/OcrService.Security.Integration.Tests/OcrService.Security.Integration.Tests.csproj"
SUFFIXES = (".cs", ".csproj", ".props", ".json", ".sql", ".sha256")


def verify_results(path, minimum):
    counters = ET.parse(path).find(
        ".//{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}Counters"
    )
    if (
        counters is None
        or int(counters.attrib["total"]) < minimum
        or counters.attrib["total"] != counters.attrib["passed"]
    ):
        raise RuntimeError("Required security cases absent, skipped or failed")


def container_baseline():
    ids = subprocess.check_output(["docker", "ps", "-aq", "--no-trunc"], text=True).split()
    if not ids:
        return {}
    state = json.loads(subprocess.check_output(["docker", "inspect"] + ids, text=True))
    return {
        c["Id"]: (c["State"]["StartedAt"], c["RestartCount"], c["State"]["Running"])
        for c in state
    }


def copy_service(service, scratch):
    for root_name in ("src", "contracts", "tests"):
        for current, dirs, files in os.walk(service / root_name):
            dirs[:] = [d for d in dirs if d not in (".git", "bin", "obj", "__pycache__")]
            for filename in files:
                source = Path(current) / filename
                if source.suffix in SUFFIXES:
                    target = scratch / source.relative_to(service)
                    target.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(source, target)
    for filename in ("Directory.Build.props", "Directory.Packages.props", "global.json"):
        if (service / filename).exists():
            shutil.copyfile(service / filename, scratch / filename)


def wait_ready(url):
    for _ in range(120):
        try:
            with urllib.request.urlopen(url, timeout=3) as response:
                if response.status == 200:
                    return
        except OSError:
            pass
        time.sleep(1)
    raise RuntimeError("Disposable Keycloak did not become ready")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--minimum", type=int, default=5)
    args = parser.parse_args()
    if args.minimum < 1:
        parser.error("A positive case minimum is required")
    service = Path(__file__).resolve().parents[2]
    realms = Path(__file__).resolve().parent / "realms"
    evidence = Path(tempfile.mkdtemp(prefix="svc6-keycloak-", dir="/tmp"))
    evidence.chmod(0o700)
    print(f"Evidence: {evidence}", flush=True)
    name = "sd6-svc6-" + uuid.uuid4().hex[:12]
    network = name + "-net"
    client_secret, admin_password = uuid.uuid4().hex, uuid.uuid4().hex
    baseline = container_baseline()
    created_network = created_container = False
    result = 1
    try:
        subprocess.run(
            ["docker", "network", "create", "--internal", "--label", "sd6.scope=svc6", network],
            check=True, stdout=subprocess.DEVNULL,
        )
        created_network = True
        subprocess.run(
            [
                "docker", "run", "-d", "--name", name, "--label", "sd6.scope=svc6",
                "--network", network,
                "-e", "KC_BOOTSTRAP_ADMIN_USERNAME=svc6-admin",
                "-e", f"KC_BOOTSTRAP_ADMIN_PASSWORD={admin_password}",
                "-e", f"SVC6_CLIENT_SECRET={client_secret}",
                "-v", f"{realms}:/opt/keycloak/data/import:ro",
                IMAGE, "start-dev", "--import-realm",
            ],
            check=True, stdout=subprocess.DEVNULL,
        )
        created_container = True
        state = json.loads(subprocess.check_output(["docker", "inspect", name], text=True))[0]
        address = state["NetworkSettings"]["Networks"][network]["IPAddress"]
        base = f"http://{address}:8080"
        wait_ready(f"{base}/realms/ocr-svc6/.well-known/openid-configuration")
        wait_ready(f"{base}/realms/ocr-svc6-foreign/.well-known/openid-configuration")
        scratch = evidence / "service"
        copy_service(service, scratch)
        flags = [
            "-p:EnableSourceControlManagerQueries=false",
            "-p:EnableSourceLink=false",
            "-p:NuGetAudit=false",
        ]
        env = dict(os.environ)
        env.update({
            "SVC6_KEYCLOAK_URL": base,
            "SVC6_CLIENT_SECRET": client_secret,
            "SVC6_ADMIN_USERNAME": "svc6-admin",
            "SVC6_ADMIN_PASSWORD": admin_password,
        })
        restore = ["dotnet", "restore", str(scratch / PROJECT), "--source",
                   str(Path.home() / ".nuget/packages")] + flags
        command = ["dotnet", "test", str(scratch / PROJECT), "--no-restore",
                   "--filter", "FullyQualifiedName~DiagnosticAccessTests",
                   "--logger", "trx;LogFileName=security.trx", "--results-directory",
                   str(evidence), "--verbosity", "minimal"] + flags
        with (evidence / "restore.log").open("w") as log:
            subprocess.run(restore, cwd=scratch, env=env, stdout=log, stderr=subprocess.STDOUT, check=True)
        with (evidence / "tests.log").open("w") as log:
            result = subprocess.run(command, cwd=scratch, env=env, stdout=log,
                                    stderr=subprocess.STDOUT, check=False).returncode
        print((evidence / "tests.log").read_text(), flush=True)
        if result == 0:
            verify_results(evidence / "security.trx", args.minimum)
        (evidence / "commands.json").write_text(json.dumps(
            {"restore": restore, "test": command, "image": IMAGE, "exit_code": result}, indent=2))
    except BaseException:
        result = 1
        raise
    finally:
        if created_container:
            with (evidence / "keycloak.log").open("w") as log:
                subprocess.run(["docker", "logs", name], stdout=log, stderr=subprocess.STDOUT, check=False)
            subprocess.run(["docker", "rm", "-f", name], check=True, stdout=subprocess.DEVNULL)
        if created_network:
            subprocess.run(["docker", "network", "rm", network], check=True, stdout=subprocess.DEVNULL)
        if baseline:
            after = container_baseline()
            assert all(after.get(k) == v for k, v in baseline.items()), "Pre-existing container state changed"
        for artifact in list(evidence.glob("*.log")) + list(evidence.glob("*.trx")):
            text = artifact.read_text(errors="replace")
            if client_secret in text or admin_password in text or "eyJ" in text:
                artifact.write_text("Sensitive-output scan failed; log redacted.\n")
                result = 1
        print(f"Own resources removed; pre-existing containers unchanged. Exit {result}.", flush=True)
    return result


if __name__ == "__main__":
    raise SystemExit(main())
