import argparse
import datetime
import hashlib
import importlib.metadata
import importlib.util
import json
import os
import platform
import ssl
import subprocess
import time
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path("/evidence")
TESTS = Path("/app/qualification")
CONTRACTS = TESTS / "contracts"


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def write_json(path, value):
    Path(path).write_text(json.dumps(value, indent=2, ensure_ascii=False) + "\n")


def initialize():
    from cryptography import x509
    from cryptography.hazmat.primitives import hashes
    from cryptography.hazmat.primitives import serialization
    from cryptography.hazmat.primitives.asymmetric import rsa
    from cryptography.x509.oid import NameOID

    tls = ROOT / "tls"
    tls.mkdir(mode=0o700)
    key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    name = x509.Name(
        [
            x509.NameAttribute(
                NameOID.COMMON_NAME, "SD6 isolated synthetic qualification"
            )
        ]
    )
    now = datetime.datetime.now(datetime.UTC)
    certificate = (
        x509.CertificateBuilder()
        .subject_name(name)
        .issuer_name(name)
        .public_key(key.public_key())
        .serial_number(x509.random_serial_number())
        .not_valid_before(now - datetime.timedelta(minutes=5))
        .not_valid_after(now + datetime.timedelta(days=2))
        .add_extension(
            x509.SubjectAlternativeName([x509.DNSName("gateway")]), critical=False
        )
        .add_extension(x509.BasicConstraints(ca=True, path_length=0), critical=True)
        .sign(key, hashes.SHA256())
    )
    (tls / "server.key").write_bytes(
        key.private_bytes(
            serialization.Encoding.PEM,
            serialization.PrivateFormat.PKCS8,
            serialization.NoEncryption(),
        )
    )
    (tls / "server.key").chmod(0o600)
    (tls / "server.crt").write_bytes(
        certificate.public_bytes(serialization.Encoding.PEM)
    )
    subprocess.run(
        [
            "/opt/ocr/bin/python",
            "-I",
            "-B",
            "/qualification/generate_multiformat.py",
            str(ROOT / "fixtures"),
            "--prepare-only",
        ],
        check=True,
    )


def manifest_and_options():
    baseline = json.loads(Path("/qualification/engine-baseline.json").read_text())
    tools = {
        "ocrmypdf": "/opt/ocr/bin/ocrmypdf",
        "tesseract": "/usr/bin/tesseract",
        "ghostscript": "/usr/bin/gs",
        "poppler": "/usr/bin/pdftotext",
        "qpdf": "/usr/bin/qpdf",
        "setsid": "/usr/bin/setsid",
    }
    versions = {}
    for name, argument, expected in [
        ("ocrmypdf", "--version", baseline["ocrmypdf_version"]),
        ("tesseract", "--version", baseline["tesseract_version"]),
        ("ghostscript", "--version", baseline["pdf_tool_versions"]["ghostscript"]),
        ("poppler", "-v", baseline["pdf_tool_versions"]["poppler"]),
        ("qpdf", "--version", baseline["pdf_tool_versions"]["qpdf"]),
    ]:
        result = subprocess.run(
            [tools[name], argument], capture_output=True, text=True, check=True
        )
        line = (result.stdout + result.stderr).splitlines()[0]
        if expected not in line.split():
            raise RuntimeError("Pinned tool version mismatch: " + name)
        versions[name] = line
    if platform.python_version() != baseline["python_version"]:
        raise RuntimeError("Pinned Python version mismatch")
    if sha(baseline["language_data_path"]) != baseline["language_data_digest"]:
        raise RuntimeError("Pinned traineddata mismatch")
    config = baseline["execution_config"]
    preparation = str(TESTS / "Engines/prepare_image.py")
    base = {
        "host_revision": "svc-2/4",
        "platform": "linux/amd64",
        "execution_config": config,
        "execution_config_digest": hashlib.sha256(
            json.dumps(config, sort_keys=True, separators=(",", ":")).encode()
        ).hexdigest(),
        "language_data_path": baseline["language_data_path"],
        "language_data_digest": baseline["language_data_digest"],
        "tool_files": {
            name: {"path": path, "sha256": sha(path)} for name, path in tools.items()
        },
        "input_preparation": {
            "revision": "image-preparation/3",
            "script_path": preparation,
            "script_sha256": sha(preparation),
            "executable_path": "/opt/ocr/bin/python",
            "executable_sha256": sha("/opt/ocr/bin/python"),
            "maximum_decoded_pixels": 25000000,
            "maximum_frames": 1000,
        },
        "observed_versions": versions,
        "python_version": platform.python_version(),
        "python_packages": sorted(
            [
                {"name": package.metadata["Name"], "version": package.version}
                for package in importlib.metadata.distributions()
            ],
            key=lambda package: package["name"].lower(),
        ),
        "native_packages": subprocess.check_output(
            ["dpkg-query", "-W", "-f=${binary:Package}=${Version}\n"], text=True
        ).splitlines(),
        "provenance": {
            "qualification_only": True,
            "images": json.loads((ROOT / "images.json").read_text()),
        },
    }
    write_json(ROOT / "engine-manifest.json", base)
    images = json.loads((ROOT / "images.json").read_text())
    scripts = {
        "preparation": str(TESTS / "Engines/prepare_multiformat.py"),
        "extraction": str(TESTS / "Engines/process_multiformat.py"),
    }
    auxiliaries = {
        name: {
            "endpoint": "https://gateway:8443/" + name + "/",
            "image_sha256": images[name]["digest"].split("sha256:")[-1],
            "version": images[name]["reference"],
            "external_fetch": False,
        }
        for name in ("tika", "gotenberg")
    }
    auxiliaries["gotenberg"]["javascript"] = False
    multi = {
        "revision": "multiformat/1",
        "base_engine_manifest_sha256": sha(ROOT / "engine-manifest.json"),
        "contract_manifest_sha256": sha(CONTRACTS / "manifest.sha256"),
        "assemblies": {
            name: sha(TESTS / (name + ".dll"))
            for name in (
                "OcrService.Infrastructure",
                "OcrService.Application",
                "PaperlessAcl.Contracts",
            )
        },
        "dependency_locks": {
            name: sha(CONTRACTS / name)
            for name in ("engine-requirements.txt", "multiformat-requirements.txt")
        },
        "scripts": {
            name: {"path": path, "sha256": sha(path)} for name, path in scripts.items()
        },
        "auxiliaries": auxiliaries,
    }
    write_json(ROOT / "multiformat-manifest.json", multi)
    settings = {
        "Profile": 1,
        "Executable": tools["ocrmypdf"],
        "PdfTextExecutable": tools["poppler"],
        "PdfValidationExecutable": tools["qpdf"],
        "TesseractExecutable": tools["tesseract"],
        "GhostscriptExecutable": tools["ghostscript"],
        "ProcessSessionExecutable": tools["setsid"],
        "LanguageDataPath": base["language_data_path"],
        "ScratchRoot": str(ROOT / "scratch"),
        "ContractsRoot": str(CONTRACTS),
        "ManifestPath": str(ROOT / "engine-manifest.json"),
        "ManifestSha256": sha(ROOT / "engine-manifest.json"),
        "DeadlineSeconds": config["deadline_seconds"],
        "MaximumConcurrency": config["maximum_concurrency"],
        "MaximumTextBytes": config["maximum_text_bytes"],
        "MaximumPdfBytes": config["maximum_pdf_bytes"],
        "MaximumCapturedCharacters": config["maximum_captured_characters"],
        "MaximumInputBytes": 20971520,
        "MaximumPages": 1000,
        "MaximumDecodedPixels": 25000000,
        "ImagePreparationEnabled": True,
        "PreparationExecutable": "/opt/ocr/bin/python",
        "PreparationScript": preparation,
        "MultiformatEnabled": True,
        "MultiformatManifestPath": str(ROOT / "multiformat-manifest.json"),
        "MultiformatManifestSha256": sha(ROOT / "multiformat-manifest.json"),
        "MultiformatPreparationScript": scripts["preparation"],
        "MultiformatExtractorScript": scripts["extraction"],
        "TikaEndpoint": auxiliaries["tika"]["endpoint"],
        "GotenbergEndpoint": auxiliaries["gotenberg"]["endpoint"],
    }
    write_json(ROOT / "options.json", settings)


def run():
    modules = {
        name: importlib.util.find_spec(name) is not None
        for name in ("django", "paperless", "documents")
    }
    forbidden = [
        path
        for path in (
            "/usr/src/paperless",
            "/app/paperless-ngx",
            "/workspace/paperless-ngx",
        )
        if Path(path).exists()
    ]
    write_json(
        ROOT / "legacy-unavailable.json",
        {"python_modules_present": modules, "legacy_paths_present": forbidden},
    )
    if any(modules.values()) or forbidden:
        raise RuntimeError(
            "Independent qualification must not contain legacy Django/parsers"
        )
    context = ssl.create_default_context(cafile=str(ROOT / "tls/server.crt"))
    client = urllib.request.build_opener(
        urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=context)
    )
    for _ in range(90):
        try:
            with client.open("https://gateway:8443/health", timeout=3) as response:
                if response.status == 200:
                    break
        except (OSError, urllib.error.URLError):
            time.sleep(1)
    else:
        raise RuntimeError("Isolated auxiliary readiness failed")
    manifest_and_options()
    environment = dict(os.environ)
    environment.update(
        {
            "OCR_MULTIFORMAT_QUALIFICATION_OPTIONS": str(ROOT / "options.json"),
            "OCR_MULTIFORMAT_FIXTURES": str(ROOT / "fixtures"),
            "OCR_MULTIFORMAT_RESULTS": str(ROOT / "results"),
            "OCR_MULTIFORMAT_TEST_PYTHON": "/opt/ocr/bin/python",
            "OCR_PREPARATION_TEST_PYTHON": "/opt/ocr/bin/python",
            "SSL_CERT_FILE": str(ROOT / "tls/server.crt"),
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
            "DOTNET_CLI_HOME": "/tmp/sd6-dotnet-cli",
        }
    )
    (ROOT / "test-results").mkdir()
    return subprocess.run(
        [
            "dotnet",
            "exec",
            "/usr/share/dotnet/sdk/10.0.402/vstest.console.dll",
            str(TESTS / "OcrService.Engine.Integration.Tests.dll"),
            "--TestCaseFilter:FullyQualifiedName~MultiformatQualificationTests|FullyQualifiedName~MultiformatEngineTests|FullyQualifiedName~GeneralCompatibilityTests|FullyQualifiedName~ProcessRunnerTests|FullyQualifiedName~InputPreparationTests",
            "--logger:trx;LogFileName=qualification.trx",
            "--ResultsDirectory:" + str(ROOT / "test-results"),
        ],
        env=environment,
    ).returncode


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=("initialize", "run"))
    args = parser.parse_args()
    if args.mode == "initialize":
        initialize()
    else:
        raise SystemExit(run())
