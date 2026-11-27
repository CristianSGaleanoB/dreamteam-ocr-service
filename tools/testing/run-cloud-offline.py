import argparse
import hashlib
import importlib.util
import json
import os
import secrets
import subprocess
import tempfile
import time
import uuid
from pathlib import Path
from types import SimpleNamespace

REPO = Path(__file__).resolve().parents[2]


def main():
    parser = argparse.ArgumentParser(
        description="Owned offline cloud runtime qualification; never contacts Azure"
    )
    parser.add_argument("--image", required=True)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--full-formats", action="store_true")
    parser.add_argument(
        "--smoke-formats",
        action="store_true",
        help="Check PNG, EML, XLSX, Off, Force and PDF/A-2 using existing converters",
    )
    parser.add_argument("--native-tests", action="store_true")
    args = parser.parse_args()
    state = args.output or Path(tempfile.mkdtemp(prefix="sd6-cloud-offline-"))
    state.mkdir(mode=0o700, parents=True, exist_ok=True)
    prefix = "sd6-cloud-" + uuid.uuid4().hex[:10]
    owned = []
    client = None
    results = {
        "state": str(state),
        "network": prefix,
        "image": args.image,
        "checks": [],
        "containers": owned,
    }
    env = dict(
        os.environ,
        BUILDX_GIT_INFO="false",
        BUILDX_GIT_CHECK_DIRTY="false",
        BUILDX_GIT_LABELS="false",
    )

    def run(command, *, check=True, data=None):
        result = subprocess.run(
            command, input=data, capture_output=True, env=env, check=False
        )
        if check and result.returncode:
            (state / "last-command.stderr").write_bytes(result.stderr)
            (state / "last-command.stdout").write_bytes(result.stdout)
            raise RuntimeError("Offline command failed: " + Path(command[0]).name)
        return result

    def docker(*arguments, **kwargs):
        return run(["docker", *map(str, arguments)], **kwargs)

    def start(name, image, extra, command=()):
        container = prefix + "-" + name
        docker(
            "run",
            "-d",
            "--name",
            container,
            "--label",
            "com.sd6.cloud-offline=" + prefix,
            "--network",
            prefix,
            "--network-alias",
            name,
            *extra,
            image,
            *command,
        )
        owned.append(container)
        return container

    def wait_for(action, timeout=45):
        limit = time.monotonic() + timeout
        while time.monotonic() < limit:
            if action():
                return
            time.sleep(0.25)
        raise RuntimeError("Offline runtime prerequisite timed out")

    def envfile(name, values):
        path = state / name
        path.write_text(
            "".join(str(k) + "=" + str(v) + "\n" for k, v in values.items())
        )
        path.chmod(0o600)
        return path

    try:
        for folder in [
            "certs",
            "keys",
            "pgkeys",
            "init",
            "artifacts",
            "receipts",
            "fixture",
            "build",
            "sockets",
        ]:
            (state / folder).mkdir(exist_ok=True, mode=0o700)
        run(
            [
                "openssl",
                "req",
                "-x509",
                "-newkey",
                "rsa:2048",
                "-nodes",
                "-days",
                "1",
                "-subj",
                "/CN=SD6 offline CA",
                "-keyout",
                str(state / "ca.key"),
                "-out",
                str(state / "certs/ca.pem"),
            ]
        )
        for name in ["ocr-db", "g5-broker", "azure-fixture", "ocr-converters"]:
            key = state / ("pgkeys" if name == "ocr-db" else "keys") / (name + ".key")
            csr = state / (name + ".csr")
            run(
                [
                    "openssl",
                    "req",
                    "-new",
                    "-newkey",
                    "rsa:2048",
                    "-nodes",
                    "-subj",
                    "/CN=" + name,
                    "-keyout",
                    str(key),
                    "-out",
                    str(csr),
                ]
            )
            ext = state / (name + ".ext")
            ext.write_text(
                "subjectAltName=DNS:" + name + "\nextendedKeyUsage=serverAuth\n"
            )
            run(
                [
                    "openssl",
                    "x509",
                    "-req",
                    "-in",
                    str(csr),
                    "-CA",
                    str(state / "certs/ca.pem"),
                    "-CAkey",
                    str(state / "ca.key"),
                    "-set_serial",
                    str(secrets.randbits(128)),
                    "-days",
                    "1",
                    "-extfile",
                    str(ext),
                    "-out",
                    str(state / "certs" / (name + ".crt")),
                ]
            )
            key.chmod(0o600)
        registry = []
        from datetime import datetime, timedelta, timezone

        now = datetime.now(timezone.utc)
        import base64

        for name, principal, types in [
            ("producer", "paperless-acl", ["DocumentReceived"]),
            ("worker", "ocr-service", ["OcrCompleted", "OcrFailed"]),
        ]:
            key = state / "keys" / (name + ".pem")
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
            public = run(
                ["openssl", "pkey", "-in", str(key), "-pubout", "-outform", "DER"]
            ).stdout
            registry.append(
                {
                    "key_id": name,
                    "principal": principal,
                    "alg": "ES256",
                    "public_key": base64.b64encode(public).decode(),
                    "environment": "cloud-offline",
                    "event_types": types,
                    "not_before": (now - timedelta(minutes=1)).strftime(
                        "%Y-%m-%dT%H:%M:%SZ"
                    ),
                    "not_after": (now + timedelta(hours=2)).strftime(
                        "%Y-%m-%dT%H:%M:%SZ"
                    ),
                    "compromised": False,
                }
            )
        registry_path = state / "certs/registry.json"
        registry_path.write_text(json.dumps({"registry_version": 1, "keys": registry}))
        password = secrets.token_hex(24)
        (state / "keys/broker-password").write_text(password)
        (state / "keys/api-key").write_text("synthetic-offline-key")
        for path in (state / "keys").iterdir():
            path.chmod(0o600)
        pg_password = secrets.token_hex(24)
        (state / "init/roles.sql").write_text(
            "CREATE ROLE ocr_runtime LOGIN PASSWORD '"
            + pg_password
            + "' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;\n"
            "GRANT CONNECT ON DATABASE ocr TO ocr_runtime;\n"
        )
        commands = "+ping +echo +hello +client|setname +client|setinfo"
        consume = "+xgroup|create +xreadgroup +xautoclaim +xpending +xack"
        broker_hash = hashlib.sha256(password.encode()).hexdigest()
        (state / "keys/users.acl").write_text(
            "user default off\n"
            + f"user ocr_worker reset on #{broker_hash} resetchannels -@all {commands} (~cloud.outcomes ~cloud.dead +xadd) (~cloud.requests {consume})\n"
            + f"user paperless_acl reset on #{broker_hash} resetchannels -@all {commands} (~cloud.requests +xadd) (~cloud.outcomes {consume})\n"
        )
        (state / "keys/users.acl").chmod(0o600)
        (state / "fixture/mode").write_text("pending")
        for path in (state / "certs").iterdir():
            path.chmod(0o644)
        docker(
            "run",
            "--rm",
            "--network",
            "none",
            "--user",
            "0",
            "--entrypoint",
            "/bin/sh",
            "-v",
            str(state) + ":/state",
            args.image,
            "-ec",
            "chown -R 1654:1654 /state/keys /state/artifacts /state/receipts /state/fixture /state/build; chown -R 999:999 /state/pgkeys /state/sockets; chmod 755 /state/certs /state/init /state/sockets; chmod 644 /state/init/roles.sql; chmod 1777 /state/build /state/fixture /state/receipts; chmod 666 /state/fixture/mode",
        )
        docker(
            "network",
            "create",
            "--internal",
            "--label",
            "com.sd6.cloud-offline=" + prefix,
            prefix,
        )
        postgres = start(
            "ocr-db",
            "postgres:18.4",
            [
                "--read-only",
                "--tmpfs",
                "/var/lib/postgresql:rw,uid=999,gid=999,size=1g",
                "--tmpfs",
                "/tmp:rw,size=32m",
                "-v",
                str(state / "sockets") + ":/var/run/postgresql",
                "-v",
                str(state / "certs") + ":/certs:ro",
                "-v",
                str(state / "pgkeys") + ":/pgkeys:ro",
                "-v",
                str(state / "init") + ":/docker-entrypoint-initdb.d:ro",
                "--env-file",
                envfile(
                    "postgres.env",
                    {"POSTGRES_PASSWORD": pg_password, "POSTGRES_DB": "ocr"},
                ),
            ],
            [
                "postgres",
                "-c",
                "ssl=on",
                "-c",
                "ssl_cert_file=/certs/ocr-db.crt",
                "-c",
                "ssl_key_file=/pgkeys/ocr-db.key",
            ],
        )
        wait_for(
            lambda: (
                docker(
                    "exec",
                    "--user",
                    "postgres",
                    postgres,
                    "pg_isready",
                    "-d",
                    "ocr",
                    check=False,
                ).returncode
                == 0
            )
        )
        common_mounts = [
            "-v",
            str(state / "certs") + ":/certs:ro",
            "-v",
            str(state / "keys") + ":/keys:ro",
        ]
        start(
            "g5-broker",
            "valkey/valkey:9-alpine",
            [
                "--user",
                "1654:1654",
                "--read-only",
                "--tmpfs",
                "/data:rw,uid=1654,gid=1654,size=64m",
                *common_mounts,
            ],
            [
                "valkey-server",
                "--port",
                "0",
                "--tls-port",
                "6379",
                "--tls-cert-file",
                "/certs/g5-broker.crt",
                "--tls-key-file",
                "/keys/g5-broker.key",
                "--tls-ca-cert-file",
                "/certs/ca.pem",
                "--tls-auth-clients",
                "no",
                "--aclfile",
                "/keys/users.acl",
                "--appendonly",
                "yes",
                "--appendfsync",
                "always",
            ],
        )
        start(
            "azure-fixture",
            args.image,
            [
                "--read-only",
                "--cap-drop",
                "ALL",
                *common_mounts,
                "-v",
                str(state / "fixture") + ":/fixture",
                "-v",
                str(REPO / "tools/testing/cloud_http_fixture.py")
                + ":/http-fixture.py:ro",
                "--entrypoint",
                "/opt/document/bin/python",
            ],
            ["-I", "-B", "/http-fixture.py", "/fixture"],
        )
        if args.full_formats or args.smoke_formats:
            tika_image = "apache/tika@sha256:90b7fa1dc018434075fce9e1d9b88b1e3d0ea6979d0cf86e116c79a8073ae973"
            office_image = "gotenberg/gotenberg@sha256:f29984bd1e226bf1b93ba90af06000afa8b315853e99d27b9aaa41b93f15c769"
            start(
                "tika",
                tika_image,
                ["--memory", "2g", "--cpus", "2", "--pids-limit", "256"],
            )
            start(
                "gotenberg",
                office_image,
                ["--memory", "2g", "--cpus", "2", "--pids-limit", "512"],
                [
                    "gotenberg",
                    "--chromium-disable-javascript=true",
                    "--chromium-deny-list=^https?://.*",
                    "--libreoffice-deny-list=.*",
                    "--api-disable-download-from=true",
                    "--webhook-disable=true",
                    "--api-timeout=120s",
                ],
            )
            converter_keys = [
                "-v",
                str(state / "certs/ocr-converters.crt")
                + ":/converter-tls/server.crt:ro",
                "-v",
                str(state / "keys/ocr-converters.key")
                + ":/converter-tls/server.key:ro",
            ]
            start(
                "ocr-converters",
                args.image,
                [
                    "--read-only",
                    "--cap-drop",
                    "ALL",
                    "--memory",
                    "512m",
                    *converter_keys,
                    "--entrypoint",
                    "/opt/document/bin/python",
                ],
                ["-I", "-B", "/app/deployment/gateway.py", "--tls", "/converter-tls"],
            )
        for project, output in [
            ("tools/OcrService.Database.Migrate", "migrate"),
            ("tools/testing/OcrService.Cloud.Verification", "client"),
        ]:
            run(
                [
                    "dotnet",
                    "publish",
                    str(REPO / project),
                    "-c",
                    "Release",
                    "-o",
                    str(state / output),
                    "-m:1",
                    "-nr:false",
                    "-p:EnableSourceControlManagerQueries=false",
                    "-p:EnableSourceLink=false",
                    "-p:UseSharedCompilation=false",
                ]
            )
        settings = {
            "Ocr__Provider": "azure-document-intelligence",
            "Ocr__CloudEnabled": "true",
            "Ocr__AllowedProviders__0": "local",
            "Ocr__AllowedProviders__1": "azure-document-intelligence",
            "Ocr__PolicyManifestPath": "/build/cloud-manifest.json",
            "Ocr__PolicyManifestSha256": "",
            "AzureDocumentIntelligence__Endpoint": "https://azure-fixture/",
            "AzureDocumentIntelligence__AllowedEndpointHosts__0": "azure-fixture",
            "AzureDocumentIntelligence__ApiKeyFile": "/keys/api-key",
            "AzureDocumentIntelligence__ResourceAlias": "offline-fixture",
            "AzureDocumentIntelligence__SubmissionTimeoutSeconds": 5,
            "AzureDocumentIntelligence__RequestTimeoutSeconds": 5,
            "CloudExecution__SubmissionPaused": "false",
            "CloudExecution__ReservationBytes": 20971520,
            "CheckpointStorage__MaximumRetainedBytes": 1073741824,
            "CheckpointStorage__MaximumBytesPerExecution": 20971520,
            "CheckpointStorage__MaximumPayloadBytes": 8388608,
            "CheckpointStorage__TerminalRetentionSeconds": 1,
            "DocumentProcessing__MaximumInputBytes": 8388608,
            "DocumentProcessing__MaximumTextBytes": 1048576,
            "DocumentProcessing__MaximumPdfBytes": 8388608,
            "DocumentProcessing__ContractsRoot": "/app/contracts",
            "DocumentProcessing__ExtractionScript": "/app/Engines/process_multiformat.py",
            "DocumentProcessing__ImagePreparationScript": "/app/Engines/prepare_multiformat.py",
            "DocumentProcessing__PdfAssemblyScript": "/app/cloud_pdf.py",
            "DocumentProcessing__TikaEndpoint": "https://ocr-converters:8443/tika/",
            "DocumentProcessing__GotenbergEndpoint": "https://ocr-converters:8443/gotenberg/",
            "G5__Enabled": "true",
            "G5__AuthoritativeEnabled": "true",
            "G5__IntakeEnabled": "true",
            "Broker__Enabled": "true",
            "Broker__Endpoint": "g5-broker:6379",
            "Broker__Username": "ocr_worker",
            "Broker__PasswordFile": "/keys/broker-password",
            "Broker__CertificateAuthorityFile": "/certs/ca.pem",
            "Broker__ServerName": "g5-broker",
            "Broker__RequestStream": "cloud.requests",
            "Broker__OutcomeStream": "cloud.outcomes",
            "Broker__DeadLetterStream": "cloud.dead",
            "Broker__RequestGroup": "cloud-workers",
            "Broker__ConsumerName": "cloud-worker",
            "Broker__ReclaimAfterMilliseconds": 2000,
            "Trust__Enabled": "true",
            "Trust__RegistryPath": "/certs/registry.json",
            "Trust__RegistrySha256": hashlib.sha256(
                registry_path.read_bytes()
            ).hexdigest(),
            "Trust__SigningKeyPath": "/keys/worker.pem",
            "Trust__KeyId": "worker",
            "Trust__Environment": "cloud-offline",
            "Artifacts__Enabled": "true",
            "Artifacts__Root": "/artifacts",
            "Diagnostics__Enabled": "false",
            "SSL_CERT_FILE": "/certs/ca.pem",
            "Database__RuntimeRole": "ocr_runtime",
            "Database__LeaseDurationSeconds": 10,
            "Delivery__MaximumDeliveryCount": 5,
            "Delivery__MaximumPublicationAttempts": 3,
            "Delivery__PublicationBackoffMilliseconds": 100,
            "Delivery__LeaseRenewalMilliseconds": 1000,
            "ConnectionStrings__OcrDb": "Host=ocr-db;Database=ocr;Username=ocr_runtime;Password="
            + pg_password
            + ";SSL Mode=VerifyFull;Root Certificate=/certs/ca.pem",
        }
        app_mounts = [
            *common_mounts,
            "-v",
            str(state / "build") + ":/build",
            "-v",
            str(state / "artifacts") + ":/artifacts",
        ]
        local_pin = (
            docker(
                "run",
                "--rm",
                "--network",
                "none",
                "--entrypoint",
                "/opt/ocr/bin/python",
                args.image,
                "-I",
                "-B",
                "-c",
                "import hashlib;from pathlib import Path;print(hashlib.sha256(Path('/app/deployment/multiformat-manifest.json').read_bytes()).hexdigest())",
            )
            .stdout.decode()
            .strip()
        )
        settings.update(
            Engine__Profile="General",
            Engine__MultiformatEnabled="true",
            Engine__ImagePreparationEnabled="true",
            Engine__ManifestPath="/app/deployment/engine-manifest-image.compatibility-v4.json",
            Engine__ManifestSha256="e45d77e84c09faf22fea6d79533451a375922ea1ddb3833f989ec963ecfb320e",
            Engine__PreparationExecutable="/opt/ocr/bin/python",
            Engine__PreparationScript="/app/Engines/prepare_image.py",
            Engine__MultiformatPreparationScript="/app/Engines/prepare_multiformat.py",
            Engine__MultiformatExtractorScript="/app/Engines/process_multiformat.py",
            Engine__MultiformatManifestPath="/app/deployment/multiformat-manifest.json",
            Engine__MultiformatManifestSha256=local_pin,
            Engine__MaximumInputBytes="8388608",
            Engine__MaximumDecodedPixels="25000000",
            Engine__TikaEndpoint="https://ocr-converters:8443/tika/",
            Engine__GotenbergEndpoint="https://ocr-converters:8443/gotenberg/",
        )
        spec = importlib.util.spec_from_file_location(
            "offline_measurement", REPO / "scripts/docker/cloud_onboarding.py"
        )
        measurement = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(measurement)
        measurement.run_offline_measurement(
            SimpleNamespace(
                docker=lambda *command, **kwargs: run(list(command)).stdout
            ),
            args.image,
            state / "build",
            measurement.filter_measurement_configuration(settings),
        )
        settings["Ocr__PolicyManifestSha256"] = hashlib.sha256(
            (state / "build/cloud-manifest.json").read_bytes()
        ).hexdigest()
        runtime_env = envfile("runtime.env", settings)
        migrator = dict(
            settings,
            ConnectionStrings__OcrDb="Host=ocr-db;Database=ocr;Username=postgres;Password="
            + pg_password
            + ";SSL Mode=VerifyFull;Root Certificate=/certs/ca.pem",
        )
        docker(
            "run",
            "--rm",
            "--network",
            prefix,
            "--env-file",
            envfile("migrator.env", migrator),
            *common_mounts,
            "-v",
            str(state / "migrate") + ":/migration:ro",
            "--entrypoint",
            "dotnet",
            args.image,
            "/migration/OcrService.Database.Migrate.dll",
        )
        docker(
            "run",
            "--rm",
            "--network",
            prefix,
            "--env-file",
            runtime_env,
            *common_mounts,
            "-v",
            str(state / "client") + ":/client:ro",
            "--entrypoint",
            "dotnet",
            args.image,
            "/client/OcrService.Cloud.Verification.dll",
            "--probe-database",
        )
        app = start(
            "worker",
            args.image,
            [
                "--read-only",
                "--tmpfs",
                "/tmp:rw,uid=1654,gid=1654,size=256m",
                "--env-file",
                runtime_env,
                *app_mounts,
                "-v",
                str(state / "client") + ":/client:ro",
            ],
        )
        docker(
            "exec",
            app,
            "dotnet",
            "/client/OcrService.Cloud.Verification.dll",
            "--probe-database",
        )
        wait_for(
            lambda: (
                docker(
                    "exec",
                    app,
                    "dotnet",
                    "OcrService.Api.dll",
                    "--probe-liveness",
                    check=False,
                ).returncode
                == 0
            )
        )
        if (
            docker(
                "exec",
                app,
                "dotnet",
                "OcrService.Api.dll",
                "--probe-readiness",
                check=False,
            ).returncode
            == 0
        ):
            raise RuntimeError("Cloud readiness claimed unverified execution")
        results["checks"].append(
            "Shared host liveness with Local and Azure providers available"
        )
        generate = """
import json
from PIL import Image
import img2pdf
from pathlib import Path
root=Path('/fixture')
Image.new('RGB',(200,200),'white').save(root/'scan.png')
(root/'scan.pdf').write_bytes(img2pdf.convert(str(root/'scan.png')))
objects=[b'<< /Type /Catalog /Pages 2 0 R >>',b'<< /Type /Pages /Kids [3 0 R] /Count 1 >>',b'<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>',b'<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>']
stream=b'BT /F1 12 Tf 20 200 Td (Invoice 12345) Tj ET'
objects.append(b'<< /Length '+str(len(stream)).encode()+b' >>\\nstream\\n'+stream+b'\\nendstream')
pdf=b'%PDF-1.4\\n'; offsets=[0]
for i,obj in enumerate(objects,1):
 offsets.append(len(pdf)); pdf+=str(i).encode()+b' 0 obj\\n'+obj+b'\\nendobj\\n'
xref=len(pdf); pdf+=b'xref\\n0 6\\n0000000000 65535 f \\n'+b''.join(f'{n:010d} 00000 n \\n'.encode() for n in offsets[1:])+b'trailer\\n<< /Size 6 /Root 1 0 R >>\\nstartxref\\n'+str(xref).encode()+b'\\n%%EOF\\n'
(root/'searchable.pdf').write_bytes(pdf)
import pikepdf
with pikepdf.open(root/'searchable.pdf') as digital:
 digital.Root.MarkInfo=pikepdf.Dictionary(Marked=True)
 digital.save(root/'digital.pdf')
with pikepdf.open(root/'scan.pdf') as scan,pikepdf.open(root/'searchable.pdf') as tail,pikepdf.Pdf.new() as selected:
 selected.pages.append(scan.pages[0]);selected.pages.append(tail.pages[0]);selected.save(root/'selected.pdf')
(root/'selected.pdf.expected.json').write_text(json.dumps(dict(media_type='application/pdf', canonical_page_count=2,
 archive_required=True,text_contains=['Invoice 12345'],archive_text_contains=['Invoice 12345'],metadata=[])))
(root/'source.txt').write_text('SD6 source text without OCR')
"""
        docker(
            "run",
            "--rm",
            "--network",
            "none",
            "-v",
            str(state / "fixture") + ":/fixture",
            "--entrypoint",
            "/opt/document/bin/python",
            args.image,
            "-I",
            "-B",
            "-c",
            generate,
        )
        client_settings = dict(
            settings,
            Broker__Username="paperless_acl",
            Trust__SigningKeyPath="/keys/producer.pem",
            Trust__KeyId="producer",
            Verification__ReceiptRoot="/receipts",
        )
        client_env = envfile("client.env", client_settings)

        def client_command(source, media, mode, archive, overrides=None):
            name = prefix + "-client-" + uuid.uuid4().hex[:6]
            owned.append(name)
            flags = []
            for key, value in (overrides or {}).items():
                if not key.startswith("Verification__"):
                    raise RuntimeError(
                        "Only explicit verifier inputs may be overridden"
                    )
                flags += ["-e", key + "=" + str(value)]
            return [
                "docker",
                "run",
                "--rm",
                "--name",
                name,
                "--label",
                "com.sd6.cloud-offline=" + prefix,
                "--network",
                prefix,
                "--env-file",
                str(client_env),
                *flags,
                *map(str, app_mounts),
                "-v",
                str(state / "client") + ":/client:ro",
                "-v",
                str(state / "receipts") + ":/receipts",
                "-v",
                str(state / "fixture") + ":/fixture:ro",
                "--entrypoint",
                "dotnet",
                args.image,
                "/client/OcrService.Cloud.Verification.dll",
                "/fixture/" + source,
                media,
                mode,
                archive,
            ]

        client = subprocess.Popen(
            client_command("scan.pdf", "application/pdf", "auto", "always"),
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env=env,
        )
        wait_for(
            lambda: (
                (state / "fixture/calls.jsonl").is_file()
                and '"GET"' in (state / "fixture/calls.jsonl").read_text()
            )
        )
        docker("stop", "--time", "10", app)
        settings["Ocr__Provider"] = "local"
        settings["CloudExecution__SubmissionPaused"] = "true"
        runtime_env = envfile("local-recovery.env", settings)
        app = start(
            "worker-local",
            args.image,
            [
                "--read-only",
                "--tmpfs",
                "/tmp:rw,uid=1654,gid=1654,size=256m",
                "--env-file",
                runtime_env,
                *app_mounts,
                "-v",
                str(state / "client") + ":/client:ro",
            ],
        )
        (state / "fixture/mode").write_text("unavailable")
        wait_for(
            lambda: (
                docker(
                    "exec",
                    app,
                    "dotnet",
                    "OcrService.Api.dll",
                    "--probe-liveness",
                    check=False,
                ).returncode
                == 0
            )
        )
        time.sleep(3)
        if docker(
            "exec", app, "dotnet", "OcrService.Api.dll", "--probe-liveness", check=False
        ).returncode:
            raise RuntimeError("Provider outage killed liveness")
        if docker(
            "exec",
            app,
            "dotnet",
            "OcrService.Api.dll",
            "--probe-readiness",
            check=False,
        ).returncode:
            raise RuntimeError(
                "Azure recovery outage incorrectly disabled selected Local readiness"
            )
        (state / "fixture/mode").write_text("complete")
        stdout, stderr = client.communicate(timeout=130)
        (state / "client-result.json").write_bytes(stdout)
        (state / "client.stderr").write_bytes(stderr)
        if client.returncode:
            raise RuntimeError("Signed cloud E2E failed")
        calls = [
            json.loads(row)
            for row in (state / "fixture/calls.jsonl").read_text().splitlines()
        ]
        if sum(row["method"] == "POST" for row in calls) != 1:
            raise RuntimeError("Cloud operation was submitted more than once")
        results["checks"].extend(
            [
                "Signed request → PostgreSQL → Azure substitute → checked text/PDF → signed outcome → receipt before ACK",
                "Azure → Local default switch and 503 recovery retain exactly one POST and the same operation",
                "Azure outage preserves Local readiness and liveness",
            ]
        )
        local_input = "from pathlib import Path;import pikepdf\nwith pikepdf.open('/fixture/scan.pdf') as source,pikepdf.Pdf.new() as target:\n for _ in range(12):target.pages.append(source.pages[0])\n target.save('/fixture/local-recovery.pdf')"
        docker(
            "run",
            "--rm",
            "--network",
            "none",
            "-v",
            str(state / "fixture") + ":/fixture",
            "--entrypoint",
            "/opt/ocr/bin/python",
            args.image,
            "-I",
            "-B",
            "-c",
            local_input,
        )
        before_local = len(calls)
        client = subprocess.Popen(
            client_command(
                "local-recovery.pdf",
                "application/pdf",
                "force",
                "always",
                {"Verification__Provider": "local"},
            ),
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env=env,
        )

        def local_leased():
            return (
                docker(
                    "exec",
                    "--user",
                    "postgres",
                    postgres,
                    "psql",
                    "-U",
                    "postgres",
                    "-d",
                    "ocr",
                    "-Atc",
                    "SELECT count(*) FROM ocr_service.jobs WHERE state='leased' AND request_body::jsonb->>'schema_id'='urn:sd6:ocr:g5:v5'",
                ).stdout.strip()
                == b"1"
            )

        wait_for(local_leased)
        docker("kill", app)
        retained_local = docker(
            "exec",
            "--user",
            "postgres",
            postgres,
            "psql",
            "-U",
            "postgres",
            "-d",
            "ocr",
            "-Atc",
            "SELECT count(*) FROM ocr_service.jobs WHERE state <> 'completed' AND request_body::jsonb->>'schema_id'='urn:sd6:ocr:g5:v5'",
        ).stdout.strip()
        if retained_local != b"1":
            raise RuntimeError("Local crash recovery boundary was not captured")
        settings["Ocr__Provider"] = "azure-document-intelligence"
        settings["CloudExecution__SubmissionPaused"] = "false"
        runtime_env = envfile("azure-after-local.env", settings)
        app = start(
            "worker-azure",
            args.image,
            [
                "--read-only",
                "--tmpfs",
                "/tmp:rw,uid=1654,gid=1654,size=256m",
                "--env-file",
                runtime_env,
                *app_mounts,
                "-v",
                str(state / "client") + ":/client:ro",
            ],
        )
        stdout, stderr = client.communicate(timeout=130)
        (state / "local-recovery-result.json").write_bytes(stdout)
        (state / "local-recovery.stderr").write_bytes(stderr)
        if (
            client.returncode
            or len((state / "fixture/calls.jsonl").read_text().splitlines())
            != before_local
        ):
            raise RuntimeError(
                "Local-bound recovery under Azure default failed or invoked Azure"
            )
        results["checks"].append(
            "Local → Azure default switch after worker kill preserves admitted Local execution and makes zero Azure calls"
        )
        before = len(calls)
        text_result = run(
            client_command("source.txt", "text/plain", "auto", "text-only")
        )
        (state / "text-client-result.json").write_bytes(text_result.stdout)
        if len((state / "fixture/calls.jsonl").read_text().splitlines()) != before:
            raise RuntimeError("Source text unnecessarily called Azure")
        results["checks"].append(
            "Source text completes through normal worker/outbox with zero additional Azure calls"
        )
        before = len((state / "fixture/calls.jsonl").read_text().splitlines())
        digital_result = run(
            client_command("digital.pdf", "application/pdf", "auto", "always")
        )
        (state / "digital-client-result.json").write_bytes(digital_result.stdout)
        if len((state / "fixture/calls.jsonl").read_text().splitlines()) != before:
            raise RuntimeError("Digital Auto unnecessarily called Azure")
        results["checks"].append(
            "Digital Auto preserves required archive without Azure analysis"
        )
        selected_result = run(
            client_command(
                "selected.pdf",
                "application/pdf",
                "auto",
                "always",
                {"Verification__Pages": 1},
            )
        )
        (state / "selection-client-result.json").write_bytes(selected_result.stdout)
        results["checks"].append(
            "First-page analysis preserves original tail pages and their text in the final archive"
        )
        query = (
            docker(
                "exec",
                "--user",
                "postgres",
                postgres,
                "psql",
                "-U",
                "postgres",
                "-d",
                "ocr",
                "-At",
                "-c",
                "SELECT count(*) FROM ocr_service.jobs WHERE state='completed'",
            )
            .stdout.decode()
            .strip()
        )
        completed_jobs = 5
        if args.full_formats or args.smoke_formats:
            fixture_root = state / "fixture/formats"
            generator = (
                REPO
                / "tests/OcrService.Engine.Integration.Tests/Fixtures/generate_multiformat.py"
            )
            docker(
                "run",
                "--rm",
                "--network",
                "none",
                "-v",
                str(state / "fixture") + ":/fixture",
                "-v",
                str(generator) + ":/generate.py:ro",
                "--entrypoint",
                "/opt/document/bin/python",
                args.image,
                "-I",
                "-B",
                "-c",
                "import runpy,sys,os;sys.argv=['/generate.py','/fixture/formats','--prepare-only'];runpy.run_path('/generate.py',run_name='__main__');os.chmod('/fixture/formats',0o1777)",
            )
            import shlex

            for job in json.loads(
                (fixture_root / "office-sources/jobs.json").read_text()
            ):
                if (
                    args.smoke_formats
                    and not args.full_formats
                    and job["extension"] != ".xlsx"
                ):
                    continue
                source = "/fixtures/office-sources/" + job["source"]
                converted = "/fixtures/" + Path(job["source"]).stem + job["extension"]
                target = "/fixtures/document" + job["extension"]
                command = (
                    "libreoffice --headless -env:UserInstallation=file:///tmp/cloud-office-profile --convert-to "
                    + shlex.quote(job["export"])
                    + " --outdir /fixtures "
                    + shlex.quote(source)
                    + " && mv "
                    + shlex.quote(converted)
                    + " "
                    + shlex.quote(target)
                )
                docker(
                    "run",
                    "--rm",
                    "--network",
                    "none",
                    "-v",
                    str(fixture_root) + ":/fixtures",
                    "--entrypoint",
                    "/bin/sh",
                    office_image,
                    "-ec",
                    command,
                )
            matrix = []
            for expected in sorted(fixture_root.glob("*.expected.json")):
                case = json.loads(expected.read_text())
                name = expected.name.removesuffix(".expected.json")
                if (
                    args.smoke_formats
                    and not args.full_formats
                    and name not in {"document.png", "document.eml", "document.xlsx"}
                ):
                    continue
                result = run(
                    client_command(
                        "formats/" + name,
                        case["media_type"],
                        "auto",
                        case["archive_policy"],
                    ),
                    check=False,
                )
                matrix.append(
                    {
                        "file": name,
                        "media": case["media_type"],
                        "passed": result.returncode == 0,
                        "result": json.loads(result.stdout)
                        if result.returncode == 0
                        else None,
                        "error": result.stderr.decode(),
                    }
                )
                (state / "format-results.json").write_text(json.dumps(matrix, indent=2))
                completed_jobs += 1
            (state / "format-results.json").write_text(json.dumps(matrix, indent=2))
            results["checks"].append(
                str(len(matrix))
                + " source-extension cases through native cloud preparation, normal worker and checked artifacts"
            )
            import shutil

            shutil.copyfile(fixture_root / "document.png", state / "fixture/off.png")
            shutil.copyfile(fixture_root / "document.jpg", state / "fixture/off.jpg")
            extras = []
            for source, media, mode, archive, overrides in [
                ("off.png", "image/png", "off", "always", {}),
                ("off.jpg", "image/jpeg", "off", "always", {}),
                ("scan.pdf", "application/pdf", "force", "always", {}),
                (
                    "scan.pdf",
                    "application/pdf",
                    "auto",
                    "always",
                    {"Verification__OutputType": "pdfa-1"},
                ),
                (
                    "scan.pdf",
                    "application/pdf",
                    "auto",
                    "always",
                    {"Verification__OutputType": "pdfa-2"},
                ),
                (
                    "scan.pdf",
                    "application/pdf",
                    "auto",
                    "always",
                    {"Verification__OutputType": "pdfa-3"},
                ),
            ]:
                if (
                    args.smoke_formats
                    and not args.full_formats
                    and (
                        source == "off.jpg"
                        or overrides.get("Verification__OutputType")
                        in {"pdfa-1", "pdfa-3"}
                    )
                ):
                    continue
                before_calls = len(
                    (state / "fixture/calls.jsonl").read_text().splitlines()
                )
                result = run(client_command(source, media, mode, archive, overrides))
                if (
                    mode == "off"
                    and len((state / "fixture/calls.jsonl").read_text().splitlines())
                    != before_calls
                ):
                    raise RuntimeError("Off mode called Azure")
                extras.append(
                    {
                        "file": source,
                        "mode": mode,
                        "overrides": overrides,
                        "result": json.loads(result.stdout),
                    }
                )
                completed_jobs += 1
            (state / "artifact-mode-results.json").write_text(
                json.dumps(extras, indent=2)
            )
            results["checks"].append(
                "Independent image Off conversion, PDF Force and actual PDF/A conformance for the recorded variants"
            )
            if not all(case["passed"] for case in matrix):
                raise RuntimeError(
                    "Format assertions failed; see the preserved individual results"
                )
        query = (
            docker(
                "exec",
                "--user",
                "postgres",
                postgres,
                "psql",
                "-U",
                "postgres",
                "-d",
                "ocr",
                "-At",
                "-c",
                "SELECT count(*) FROM ocr_service.jobs WHERE state='completed'",
            )
            .stdout.decode()
            .strip()
        )
        if query != str(completed_jobs):
            raise RuntimeError("Terminal job evidence is incomplete")
        results["completed_jobs"] = completed_jobs
        docker("stop", "--time", "10", app)
        backup = docker(
            "exec",
            "--user",
            "postgres",
            postgres,
            "pg_dump",
            "-U",
            "postgres",
            "-Fc",
            "-d",
            "ocr",
        ).stdout
        (state / "checkpoint-backup.dump").write_bytes(backup)
        (state / "checkpoint-backup.dump").chmod(0o600)
        docker(
            "exec",
            "--user",
            "postgres",
            postgres,
            "createdb",
            "-U",
            "postgres",
            "ocr_restored",
        )
        docker(
            "exec",
            "-i",
            "--user",
            "postgres",
            postgres,
            "pg_restore",
            "-U",
            "postgres",
            "-d",
            "ocr_restored",
            data=backup,
        )
        fingerprints = {}
        for table in [
            "jobs",
            "job_providers",
            "outbox",
            "provider_executions",
            "provider_payloads",
            "checkpoint_capacity",
            "provider_rate",
            "schema_migrations",
        ]:
            statement = (
                "SELECT encode(sha256(convert_to(COALESCE(string_agg(row_to_json(t)::text,'' ORDER BY row_to_json(t)::text),''),'UTF8')),'hex') FROM ocr_service."
                + table
                + " t"
            )
            values = [
                docker(
                    "exec",
                    "--user",
                    "postgres",
                    postgres,
                    "psql",
                    "-U",
                    "postgres",
                    "-d",
                    database,
                    "-At",
                    "-c",
                    statement,
                )
                .stdout.decode()
                .strip()
                for database in ["ocr", "ocr_restored"]
            ]
            if values[0] != values[1]:
                raise RuntimeError("Restored checkpoint or terminal state differs")
            fingerprints[table] = values[0]
        (state / "restore-evidence.json").write_text(
            json.dumps(
                {
                    "backup_sha256": hashlib.sha256(backup).hexdigest(),
                    "tables": fingerprints,
                },
                indent=2,
            )
        )
        results["checks"].append(
            "Actual PostgreSQL dump/restore preserves job, outbox, provider IDs, checkpoint bytes, capacity and pacing state"
        )
        calls = [
            json.loads(row)
            for row in (state / "fixture/calls.jsonl").read_text().splitlines()
        ]
        results["post_attempts"] = sum(row["method"] == "POST" for row in calls)
        results["get_attempts"] = sum(row["method"] == "GET" for row in calls)
        if args.native_tests:
            fixture_identity = uuid.uuid4()
            docker(
                "exec",
                "--user",
                "postgres",
                postgres,
                "psql",
                "-U",
                "postgres",
                "-d",
                "postgres",
                "-c",
                "CREATE SCHEMA adi_test_fixture; CREATE TABLE adi_test_fixture.identity(value uuid); INSERT INTO adi_test_fixture.identity VALUES ('"
                + str(fixture_identity)
                + "')",
            )
            fixture_path = state / "postgres-fixture.json"
            fixture_path.write_text(
                json.dumps(
                    {
                        "socket_directory": str(state / "sockets"),
                        "identity": str(fixture_identity),
                    }
                )
            )
            env["OCR_PROVIDER_TEST_FIXTURE"] = str(fixture_path)
            command = [
                "dotnet",
                "test",
                str(
                    REPO
                    / "tests/OcrService.Engine.Integration.Tests/OcrService.Engine.Integration.Tests.csproj"
                ),
                "-c",
                "Release",
                "-m:1",
                "-nr:false",
                "-p:EnableSourceControlManagerQueries=false",
                "-p:EnableSourceLink=false",
                "-p:UseSharedCompilation=false",
                "--filter",
                "FullyQualifiedName~ProviderExecutionStoreTests",
                "--logger",
                "trx;LogFileName=postgres.trx",
                "--results-directory",
                str(state / "results"),
            ]
            result = run(command)
            (state / "postgres-tests.log").write_bytes(result.stdout + result.stderr)
            results["checks"].append(
                "Native PostgreSQL checkpoint and rate/fencing regressions"
            )
        results["status"] = "PASS"
    except Exception as error:
        results["status"] = "FAIL"
        results["reason"] = (
            str(error) if isinstance(error, RuntimeError) else type(error).__name__
        )
        raise
    finally:
        for container in owned:
            log = docker("logs", container, check=False)
            (state / (container + ".log")).write_bytes(log.stdout + log.stderr)
            docker("stop", "--time", "10", container, check=False)
        if client is not None and client.poll() is not None:
            stdout, stderr = client.communicate()
            (state / "client-final.stdout").write_bytes(stdout)
            (state / "client-final.stderr").write_bytes(stderr)
        results["resources_final_state"] = (
            "Owned runtime containers stopped; transient --rm clients exited; named network retained; no existing resources changed"
        )
        (state / "report.json").write_text(json.dumps(results, indent=2))
        print(
            json.dumps(
                {"status": results.get("status"), "report": str(state / "report.json")}
            )
        )


if __name__ == "__main__":
    main()
