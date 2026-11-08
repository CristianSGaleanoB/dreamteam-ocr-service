import hashlib
import importlib.util
import json
import secrets
import socket
import subprocess
import tempfile
import uuid
from pathlib import Path


def main():
    service = Path(__file__).resolve().parents[2]
    spec = importlib.util.spec_from_file_location(
        "keycloak_lane", Path(__file__).with_name("run-keycloak.py")
    )
    lane = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(lane)
    evidence = Path(tempfile.mkdtemp(prefix="official-iam-", dir="/tmp"))
    evidence.chmod(0o700)
    print(f"Evidence: {evidence}", flush=True)
    project = "sd6-iam-test-" + uuid.uuid4().hex[:12]
    baseline = lane.container_baseline()
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        port = probe.getsockname()[1]
    private_values = [secrets.token_hex(32) for _ in range(4)]
    certificate = evidence / "server.crt"
    private_key = evidence / "server.key"
    settings = evidence / "compose.env"
    test_settings = evidence / "test.env"
    compose = [
        "docker",
        "compose",
        "--env-file",
        str(settings),
        "-p",
        project,
        "-f",
        str(service / "docker/compose/compose.iam.yaml"),
    ]
    flags = [
        "-p:EnableSourceControlManagerQueries=false",
        "-p:EnableSourceLink=false",
        "-p:NuGetAudit=false",
        "-m:1",
        "-nr:false",
    ]
    started = False
    result = 1

    def run_logged(command, filename, *, check=True):
        with (evidence / filename).open("w") as log:
            return subprocess.run(
                command, stdout=log, stderr=subprocess.STDOUT, check=check
            ).returncode

    try:
        run_logged(
            [
                "openssl",
                "req",
                "-x509",
                "-newkey",
                "rsa:2048",
                "-nodes",
                "-keyout",
                str(private_key),
                "-out",
                str(certificate),
                "-days",
                "1",
                "-subj",
                "/CN=keycloak",
                "-addext",
                "subjectAltName=DNS:keycloak",
            ],
            "certificate.log",
        )
        private_key.chmod(0o600)
        settings.write_text(
            "\n".join(
                [
                    f"KEYCLOAK_HTTPS_PORT={port}",
                    f"KEYCLOAK_DB_PASSWORD={private_values[0]}",
                    f"KEYCLOAK_ACL_CLIENT_SECRET={private_values[1]}",
                    f"KEYCLOAK_OPERATOR_CLIENT_SECRET={private_values[2]}",
                    f"KEYCLOAK_DJANGO_CLIENT_SECRET={private_values[3]}",
                    f"KEYCLOAK_TLS_CERT_FILE={certificate}",
                    f"KEYCLOAK_TLS_KEY_FILE={private_key}",
                    "",
                ]
            )
        )
        settings.chmod(0o600)
        run_logged(compose + ["config", "--quiet"], "compose-check.log")
        started = True
        run_logged(
            compose
            + ["up", "-d", "--wait", "--wait-timeout", "240", "--pull", "never"],
            "startup.log",
        )
        discovery = (
            f"https://keycloak:{port}/realms/ocr-svc6/.well-known/openid-configuration"
        )
        curl = [
            "curl",
            "--silent",
            "--show-error",
            "--fail",
            "--noproxy",
            "*",
            "--max-time",
            "15",
            "--resolve",
            f"keycloak:{port}:127.0.0.1",
        ]
        run_logged(curl + ["--cacert", str(certificate), discovery], "discovery.json")
        metadata = json.loads((evidence / "discovery.json").read_text())
        assert metadata["issuer"] == f"https://keycloak:{port}/realms/ocr-svc6"
        assert run_logged(curl + [discovery], "untrusted-ca.log", check=False) == 60
        assert (
            run_logged(
                [
                    "curl",
                    "--silent",
                    "--show-error",
                    "--fail",
                    "--noproxy",
                    "*",
                    "--max-time",
                    "5",
                    f"http://127.0.0.1:{port}/realms/ocr-svc6",
                ],
                "plaintext.log",
                check=False,
            )
            != 0
        )
        scratch = evidence / "service"
        lane.copy_service(service, scratch)
        csproj = scratch / lane.PROJECT
        run_logged(
            [
                "dotnet",
                "restore",
                str(csproj),
                "--source",
                str(Path.home() / ".nuget/packages"),
                "--disable-parallel",
            ]
            + flags,
            "restore.log",
        )
        run_logged(
            ["dotnet", "build", str(csproj), "--no-restore", "-warnaserror"] + flags,
            "build.log",
        )
        test_settings.write_text(
            "\n".join(
                [
                    f"OFFICIAL_IAM_AUTHORITY={metadata['issuer']}",
                    f"OFFICIAL_IAM_ACL_SECRET={private_values[1]}",
                    f"OFFICIAL_IAM_OPERATOR_SECRET={private_values[2]}",
                    f"OFFICIAL_IAM_DJANGO_SECRET={private_values[3]}",
                    f"SSL_CERT_FILE={certificate}",
                    "NO_PROXY=keycloak,localhost,127.0.0.1",
                    "DOTNET_CLI_TELEMETRY_OPTOUT=1",
                    "",
                ]
            )
        )
        test_settings.chmod(0o600)
        assembly = (
            csproj.parent
            / "bin/Debug/net10.0/OcrService.Security.Integration.Tests.dll"
        )
        command = [
            "docker",
            "run",
            "--rm",
            "--init",
            "--network",
            project + "_iam",
            "--env-file",
            str(test_settings),
            "--mount",
            f"type=bind,src={evidence},dst={evidence}",
            "--workdir",
            str(scratch),
            "mcr.microsoft.com/dotnet/sdk:10.0.402",
            "dotnet",
            "/usr/share/dotnet/sdk/10.0.402/vstest.console.dll",
            str(assembly),
            "/TestCaseFilter:FullyQualifiedName~OfficialIamAccessTests",
            "/Logger:trx;LogFileName=official-iam.trx",
            f"/ResultsDirectory:{evidence}",
        ]
        result = run_logged(command, "tests.log", check=False)
        if result != 0:
            raise RuntimeError(
                "Official IAM tests failed; inspect the redacted evidence"
            )
        lane.verify_results(evidence / "official-iam.trx", 8)
        (evidence / "checks.json").write_text(
            json.dumps(
                {
                    "compose": "docker/compose/compose.iam.yaml",
                    "realm": "docker/keycloak/ocr-realm.json",
                    "issuer": metadata["issuer"],
                    "trusted_discovery": True,
                    "untrusted_ca_rejected": True,
                    "plaintext_on_https_port_rejected": True,
                    "internal_http_listener_rejected": True,
                    "synthetic_credentials": True,
                    "ocr_execution": False,
                    "status_reader": "empty test spy",
                    "minimum_tests": 8,
                    "configuration_sha256": {
                        name: hashlib.sha256((service / name).read_bytes()).hexdigest()
                        for name in ("docker/compose/compose.iam.yaml", "docker/keycloak/ocr-realm.json")
                    },
                },
                indent=2,
            )
        )
    except BaseException:
        result = 1
        raise
    finally:
        cleanup_ok = True
        if started:
            run_logged(compose + ["logs", "--no-color"], "iam.log", check=False)
            if run_logged(
                compose + ["down", "--volumes", "--remove-orphans"],
                "cleanup.log",
                check=False,
            ):
                cleanup_ok = False
                result = 1
        after = lane.container_baseline()
        unchanged = all(after.get(key) == value for key, value in baseline.items())
        if not unchanged:
            result = 1
        for artifact in evidence.iterdir():
            if artifact.suffix in (".log", ".trx", ".json"):
                content = artifact.read_text(errors="replace")
                if (
                    any(value in content for value in private_values)
                    or "eyJ" in content
                ):
                    artifact.write_text("Sensitive-output scan failed; log redacted.\n")
                    result = 1
        for private in (settings, test_settings, private_key):
            private.unlink(missing_ok=True)
        (evidence / "cleanup-checks.json").write_text(
            json.dumps(
                {
                    "compose_cleanup_succeeded": cleanup_ok,
                    "pre_existing_containers_unchanged": unchanged,
                    "temporary_private_files_removed": True,
                    "exit_code": result,
                },
                indent=2,
            )
        )
        print(
            f"Compose cleanup: {cleanup_ok}; pre-existing containers unchanged: {unchanged}; exit {result}.",
            flush=True,
        )
        if result == 0:
            print((evidence / "tests.log").read_text(), flush=True)
    return result


if __name__ == "__main__":
    raise SystemExit(main())
