import argparse
import hashlib
import importlib.util
import json
import os
import re
import shlex
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path
from uuid import uuid4
from zipfile import ZipFile

EXTENSIONS = (
    "pdf",
    "jpg",
    "png",
    "tif",
    "tiff",
    "gif",
    "bmp",
    "webp",
    "heic",
    "txt",
    "csv",
    "eml",
    "doc",
    "docx",
    "xls",
    "xlsx",
    "ppt",
    "pptx",
    "ppsx",
    "odp",
    "ods",
    "odt",
    "odg",
    "rtf",
    "md",
)
LABEL = "sd6.multiformat.run"


class ContainerStageError(RuntimeError):
    def __init__(self, details):
        self.details = details
        super().__init__(
            "Isolated stage failed: "
            + details["stage"]
            + "; docker_start_exit="
            + str(details["docker_start_exit_code"])
            + "; container_exit="
            + str(
                details["container_exit_code"]
                if details["container_exit_code"] is not None
                else "unknown"
            )
            + "; state="
            + str(details.get("status", "unknown"))
            + "; oom_killed="
            + str(details.get("oom_killed", "unknown"))
            + "; state_error="
            + str(details.get("state_error", ""))
            + "; command="
            + str((details.get("failed_command") or {}).get("invocation", "unknown"))
            + "; missing_artifacts="
            + json.dumps(details.get("missing_artifacts", []))
            + "; log="
            + details["log"]
            + "; output="
            + details["output_tail"]
        )


def start_container(identifier, role, evidence, *, detach=False):
    log_path = evidence / (role + ".log")
    with log_path.open("w") as log:
        started = docker(
            "start", *([] if detach else ["-a"]), identifier, log=log, check=False
        )
    inspected = docker(
        "inspect", "--format", "{{json .State}}", identifier, check=False
    )
    state = {}
    if inspected.returncode == 0:
        try:
            state = json.loads(inspected.stdout)
        except (TypeError, ValueError):
            pass
    details = {
        "stage": role,
        "container_id": identifier,
        "docker_start_exit_code": started.returncode,
        "container_exit_code": state.get("ExitCode"),
        "status": state.get("Status", "unknown"),
        "state_error": state.get("Error", ""),
        "oom_killed": state.get("OOMKilled"),
        "state_inspection_exit_code": inspected.returncode,
        "log": str(log_path),
    }
    if role == "office-fixtures":
        details.update(office_diagnostics(log_path))
    with log_path.open("rb") as log:
        log.seek(0, 2)
        log.seek(max(0, log.tell() - 4096))
        details["output_tail"] = (
            log.read().decode("utf-8", errors="replace").replace("\0", "")
        )
    (evidence / (role + "-state.json")).write_text(json.dumps(details, indent=2) + "\n")
    if (
        started.returncode != 0
        or not state
        or (not detach and state.get("ExitCode") != 0)
        or (detach and not state.get("Running"))
    ):
        raise ContainerStageError(details)


def office_diagnostics(log_path):
    invocations, artifacts = {}, {}
    failed = None
    with log_path.open(errors="replace") as log:
        for line in log:
            fields = line.rstrip("\n").split("\t", 3)
            if fields[0] == "OFFICE_COMMAND_BEGIN" and len(fields) >= 3:
                invocations[fields[1]] = fields[2][:2048]
            elif fields[0] == "OFFICE_COMMAND_END" and len(fields) >= 3:
                if fields[2].isdigit() and int(fields[2]) != 0:
                    failed = {
                        "step": fields[1],
                        "exit_code": int(fields[2]),
                        "invocation": invocations.get(fields[1], "unknown"),
                    }
            elif fields[0] == "OFFICE_ARTIFACT" and len(fields) == 4:
                artifacts[fields[1]] = {
                    "path": fields[1],
                    "present": fields[2] == "true",
                    "bytes": fields[3],
                }
    return {
        "failed_command": failed,
        "expected_artifacts": list(artifacts.values()),
        "missing_artifacts": [
            path for path, data in artifacts.items() if not data["present"]
        ],
    }


def office_container_options(user):
    options = [
        "--entrypoint",
        "/bin/sh",
        "--user",
        user,
        "--workdir",
        "/tmp",
        "--tmpfs",
        "/tmp:rw,nosuid,nodev,noexec,size=536870912,mode=1777",
    ]
    for name, value in {
        "HOME": "home",
        "XDG_CACHE_HOME": "cache",
        "XDG_CONFIG_HOME": "config",
        "XDG_DATA_HOME": "data",
        "XDG_RUNTIME_DIR": "runtime",
        "TMPDIR": "tmp",
    }.items():
        options += ["--env", name + "=/tmp/sd6-office/" + value]
    return options


def office_script(jobs):
    lines = [
        "set -eu",
        "umask 077",
    ]
    lines += """run_command() {
  office_step="$1"
  shift
  printf 'OFFICE_COMMAND_BEGIN\\t%s\\t' "$office_step"
  printf ' <%s>' "$@"
  printf '\\n'
  if "$@"; then office_code=0; else office_code=$?; fi
  printf 'OFFICE_COMMAND_END\\t%s\\t%s\\n' "$office_step" "$office_code"
  return "$office_code"
}
report_artifact() {
  if test -f "$1"; then office_present=true; office_bytes=$(stat -c %s "$1"); else office_present=false; office_bytes=0; fi
  printf 'OFFICE_ARTIFACT\\t%s\\t%s\\t%s\\n' "$1" "$office_present" "$office_bytes"
}
require_artifact() {
  test -f "$1" && test -s "$1"
}""".splitlines()
    lines += [
        'mkdir -p "$HOME" "$XDG_CACHE_HOME/fontconfig" "$XDG_CONFIG_HOME" "$XDG_DATA_HOME" "$XDG_RUNTIME_DIR" "$TMPDIR" /tmp/sd6-office/profile',
        'for directory in "$HOME" "$XDG_CACHE_HOME" "$XDG_CONFIG_HOME" "$XDG_DATA_HOME" "$XDG_RUNTIME_DIR" "$TMPDIR" /tmp/sd6-office/profile; do',
        '  test -w "$directory"',
        '  test "$(stat -c %u "$directory")" = "$(id -u)"',
        '  test "$(stat -c %a "$directory")" = 700',
        "done",
        'printf "OFFICE_RUNTIME uid=%s gid=%s HOME=%s XDG_CACHE_HOME=%s XDG_CONFIG_HOME=%s XDG_RUNTIME_DIR=%s TMPDIR=%s\\n" "$(id -u)" "$(id -g)" "$HOME" "$XDG_CACHE_HOME" "$XDG_CONFIG_HOME" "$XDG_RUNTIME_DIR" "$TMPDIR"',
        "run_command font-cache fc-cache -f",
        "run_command font-match fc-match sans-serif",
        'test -n "$(find "$XDG_CACHE_HOME/fontconfig" -type f -name "*cache-*" -print -quit)"',
        'printf "FONTCONFIG_CACHE_WRITTEN\\n"',
        "if office_launcher=$(command -v libreoffice); then :; elif office_launcher=$(command -v soffice); then :; else run_command locate-office-cli false; fi",
        'run_command office-version "$office_launcher" -env:UserInstallation=file:///tmp/sd6-office/profile --version',
    ]
    for job in jobs:
        if not re.fullmatch(r"[a-z]+\.fod[tspg]", job["source"]) or not re.fullmatch(
            r"\.[a-z0-9]+", job["extension"]
        ):
            raise RuntimeError("Invalid generated fixture name")
        source = "/fixtures/office-sources/" + job["source"]
        converted = "/fixtures/" + Path(job["source"]).stem + job["extension"]
        target = "/fixtures/document" + job["extension"]
        lines.append(
            "if run_command "
            + shlex.quote("convert-" + job["extension"])
            + ' "$office_launcher" --headless -env:UserInstallation=file:///tmp/sd6-office/profile --convert-to '
            + shlex.quote(job["export"])
            + " --outdir /fixtures "
            + shlex.quote(source)
            + "; then conversion_status=0; else conversion_status=$?; fi"
        )
        lines += [
            "report_artifact " + shlex.quote(converted),
            "report_artifact " + shlex.quote(target),
            'if test "$conversion_status" -ne 0; then exit "$conversion_status"; fi',
            "run_command "
            + shlex.quote("require-converted-" + job["extension"])
            + " require_artifact "
            + shlex.quote(converted),
            "run_command "
            + shlex.quote("rename-" + job["extension"])
            + " mv "
            + shlex.quote(converted)
            + " "
            + shlex.quote(target),
            "report_artifact " + shlex.quote(target),
            "run_command "
            + shlex.quote("require-final-" + job["extension"])
            + " require_artifact "
            + shlex.quote(target),
        ]
    return "\n".join(lines) + "\n"


def verify_office_smoke(evidence):
    with ZipFile(evidence / "fixtures/document.docx") as document:
        if document.testzip() is not None:
            raise RuntimeError("Office smoke generated a corrupt DOCX")
        xml = ET.fromstring(document.read("word/document.xml"))
        text = "".join(xml.itertext())
    if "SD6 Fontconfig regression 12345" not in text:
        raise RuntimeError("Office smoke lost the synthetic source text")
    output = (evidence / "office-fixtures.log").read_text()
    if "FONTCONFIG_CACHE_WRITTEN" not in output or "Fontconfig error:" in output:
        raise RuntimeError(
            "Office smoke did not initialize a writable Fontconfig cache"
        )
    return {
        "status": "PASSED",
        "text_preserved": True,
        "docx_sha256": hashlib.sha256(
            (evidence / "fixtures/document.docx").read_bytes()
        ).hexdigest(),
    }


def docker(*arguments, log=None, check=True):
    environment = dict(os.environ)
    environment.update({"BUILDX_GIT_INFO": "false", "DOCKER_BUILDKIT": "1"})
    result = subprocess.run(
        ["docker", *arguments],
        stdout=log or subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        env=environment,
        check=False,
    )
    if check and result.returncode:
        raise RuntimeError(
            "Docker command failed: "
            + arguments[0]
            + (
                "; see the owned evidence log"
                if log
                else "; daemon/image access required"
            )
        )
    return result


def baseline():
    ids = docker("ps", "-aq", "--no-trunc").stdout.split()
    if not ids:
        return {}
    output = docker(
        "inspect",
        "--format",
        "{{.Id}} {{.State.StartedAt}} {{.State.Running}} {{.RestartCount}}",
        *ids,
    ).stdout
    return {line.split()[0]: line.split()[1:] for line in output.splitlines()}


def image(reference):
    if not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9._/@:+-]+", reference):
        raise ValueError("Invalid image reference")
    data = json.loads(docker("image", "inspect", reference).stdout)[0]
    if data["Os"] != "linux" or data["Architecture"] != "amd64":
        raise RuntimeError(
            "Qualification requires the existing pinned linux/amd64 engine platform"
        )
    digests = data.get("RepoDigests") or []
    if not digests or not re.fullmatch(r".+@sha256:[0-9a-f]{64}", digests[0]):
        raise RuntimeError(
            "An auxiliary registry digest is required; load the selected versioned image first"
        )
    return {"reference": reference, "digest": digests[0], "image_id": data["Id"]}


def owned(kind, name, run_id):
    template = (
        '{{index .Config.Labels "' + LABEL + '"}}'
        if kind == "container"
        else '{{index .Labels "' + LABEL + '"}}'
    )
    result = docker(kind, "inspect", "--format", template, name, check=False)
    return result.returncode == 0 and result.stdout.strip() == run_id


def results(path):
    namespace = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    output = {extension: {"status": "NOT EXECUTED"} for extension in EXTENSIONS}
    counters = {}
    if path.exists():
        root = ET.parse(path).getroot()
        counts = root.find(".//t:Counters", namespace)
        counters = dict(counts.attrib) if counts is not None else {}
        for node in root.findall(".//t:UnitTestResult", namespace):
            if (
                "ActualIndependentProcessingPreservesEachSyntheticFormat"
                not in node.attrib.get("testName", "")
            ):
                continue
            match = re.search(
                r'extension:\s*["\']\.(\w+)["\']', node.attrib["testName"]
            )
            if match and match[1] in output:
                output[match[1]] = {
                    "status": node.attrib.get("outcome", "Unknown").upper()
                }
                error = node.find("t:Output/t:ErrorInfo/t:Message", namespace)
                if error is not None and error.text:
                    output[match[1]]["error"] = error.text[:1024]
    total, passed = int(counters.get("total", "0")), int(counters.get("passed", "0"))
    return {
        "formats": output,
        "counters": counters,
        "all_formats_passed": all(
            value["status"] == "PASSED" for value in output.values()
        ),
        "all_tests_passed": total >= 97 and total == passed,
    }


def copy_context(service, destination):
    spec = importlib.util.spec_from_file_location(
        "sd6_source_copy", service / "docker/prepare-build-contexts.py"
    )
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    paths = [
        "Dockerfile",
        "global.json",
        "Directory.Build.props",
        "Directory.Packages.props",
        "src",
        "contracts",
        "tests/Directory.Build.props",
        "tests/OcrService.Engine.Integration.Tests",
    ]
    for relative in paths:
        module.copy_source(service / relative, destination / relative)
    helpers = service / "tests/OcrService.Engine.Integration.Tests/Fixtures"
    for name in (
        "qualification_inside.py",
        "qualification_relay.py",
        "generate_multiformat.py",
    ):
        module.copy_source(helpers / name, destination / "qualification" / name)
    module.copy_source(
        service / "docker/manifests/engine-manifest-image.compatibility-v4.json",
        destination / "qualification/engine-baseline.json",
    )
    dockerfile = (
        (destination / "Dockerfile").read_text()
        + "\n"
        + (helpers / "qualification.Dockerfile").read_text()
    )
    (destination / "Dockerfile.qualification").write_text(dockerfile)
    hashes = {
        str(path.relative_to(destination)): hashlib.sha256(
            path.read_bytes()
        ).hexdigest()
        for path in sorted(destination.rglob("*"))
        if path.is_file()
    }
    return hashes


def run(args):
    service = Path(__file__).resolve().parents[2]
    run_id = uuid4().hex
    prefix = "sd6-multiformat-" + run_id[:12]
    evidence = Path(tempfile.mkdtemp(prefix=prefix + "-", dir="/tmp"))
    evidence.chmod(0o700)
    print("Evidence: " + str(evidence), flush=True)
    summary = {
        "status": "BLOCKED",
        "formats": {extension: {"status": "NOT EXECUTED"} for extension in EXTENSIONS},
    }
    previous = None
    exit_status = 1
    containers, networks = [], []
    user = str(os.getuid()) + ":" + str(os.getgid())

    def container(
        role,
        runtime_image,
        command=(),
        network="none",
        mounts=(),
        detach=False,
        extra=(),
    ):
        name = prefix + "-" + role
        options = [
            "create",
            "--name",
            name,
            "--label",
            LABEL + "=" + run_id,
            "--network",
            network,
            "--cap-drop",
            "ALL",
            "--security-opt",
            "no-new-privileges:true",
            "--pids-limit",
            "512",
            "--memory",
            "2g",
            "--cpus",
            "2",
            *extra,
        ]
        for mount in mounts:
            options += ["--mount", mount]
        identifier = docker(*options, runtime_image, *command).stdout.strip()
        containers.append(identifier)
        start_container(identifier, role, evidence, detach=detach)
        return identifier

    try:
        previous = baseline()
        images = {
            name: image(reference)
            for name, reference in (
                [("gotenberg", args.gotenberg_image)]
                if getattr(args, "office_smoke", False)
                else [("tika", args.tika_image), ("gotenberg", args.gotenberg_image)]
            )
        }
        (evidence / "images.json").write_text(json.dumps(images, indent=2) + "\n")
        (evidence / "baseline.json").write_text(json.dumps(previous, indent=2) + "\n")
        if getattr(args, "office_smoke", False):
            sources = evidence / "fixtures/office-sources"
            sources.mkdir(parents=True)
            source = (
                service
                / "tests/OcrService.Engine.Integration.Tests/Fixtures/fontconfig.fodt"
            )
            (sources / "fontconfig.fodt").write_bytes(source.read_bytes())
            jobs = [
                {
                    "source": "fontconfig.fodt",
                    "extension": ".docx",
                    "export": "docx:Office Open XML Text",
                }
            ]
            (evidence / "fixtures/convert-office.sh").write_text(office_script(jobs))
            container(
                "office-fixtures",
                images["gotenberg"]["image_id"],
                ["/fixtures/convert-office.sh"],
                mounts=[
                    "type=bind,source="
                    + str(evidence / "fixtures")
                    + ",target=/fixtures"
                ],
                extra=office_container_options(user),
            )
            summary["office_smoke"] = verify_office_smoke(evidence)
            summary["status"] = "OFFICE FONTCONFIG SMOKE PASSED; FORMATS NOT QUALIFIED"
            exit_status = 0
        elif not args.run:
            summary["status"] = "PREFLIGHT PASSED; NO RESOURCES CREATED"
            exit_status = 0
        else:
            context = evidence / "context"
            hashes = copy_context(service, context)
            (evidence / "source-hashes.json").write_text(
                json.dumps(hashes, indent=2) + "\n"
            )
            with (evidence / "build.log").open("w") as log:
                docker(
                    "build",
                    "--platform",
                    "linux/amd64",
                    "--provenance=false",
                    "--target",
                    "qualification",
                    "--label",
                    LABEL + "=" + run_id,
                    "-t",
                    prefix + ":qualification",
                    "-f",
                    str(context / "Dockerfile.qualification"),
                    str(context),
                    log=log,
                )
            candidate = json.loads(
                docker("image", "inspect", prefix + ":qualification").stdout
            )[0]["Id"]
            (evidence / "qualification-image.json").write_text(
                json.dumps({"image_id": candidate, "source_sha256": hashes}, indent=2)
                + "\n"
            )
            evidence_mount = "type=bind,source=" + str(evidence) + ",target=/evidence"
            container(
                "initialize",
                candidate,
                ["initialize"],
                mounts=[evidence_mount],
                extra=["--user", user],
            )
            jobs = json.loads(
                (evidence / "fixtures/office-sources/jobs.json").read_text()
            )
            (evidence / "fixtures/convert-office.sh").write_text(office_script(jobs))
            container(
                "office-fixtures",
                images["gotenberg"]["image_id"],
                ["/fixtures/convert-office.sh"],
                mounts=[
                    "type=bind,source="
                    + str(evidence / "fixtures")
                    + ",target=/fixtures"
                ],
                extra=office_container_options(user),
            )
            if any(
                not (evidence / ("fixtures/document." + extension)).is_file()
                for extension in EXTENSIONS
            ):
                raise RuntimeError("Actual synthetic fixture generation is incomplete")
            for suffix in ("tika", "gotenberg", "front"):
                name = prefix + "-" + suffix
                docker(
                    "network",
                    "create",
                    "--internal",
                    "--label",
                    LABEL + "=" + run_id,
                    name,
                )
                networks.append(name)
            tika_net, gotenberg_net, front_net = networks
            container(
                "tika",
                images["tika"]["image_id"],
                network=tika_net,
                detach=True,
                extra=["--network-alias", "tika"],
            )
            container(
                "gotenberg",
                images["gotenberg"]["image_id"],
                [
                    "gotenberg",
                    "--chromium-disable-javascript=true",
                    "--chromium-deny-list=^https?://.*",
                    "--libreoffice-deny-list=.*",
                    "--api-disable-download-from=true",
                    "--webhook-disable=true",
                    "--api-timeout=120s",
                ],
                network=gotenberg_net,
                detach=True,
                extra=["--network-alias", "gotenberg"],
            )
            gateway_name = prefix + "-gateway"
            gateway = docker(
                "create",
                "--name",
                gateway_name,
                "--label",
                LABEL + "=" + run_id,
                "--network",
                front_net,
                "--network-alias",
                "gateway",
                "--user",
                user,
                "--cap-drop",
                "ALL",
                "--security-opt",
                "no-new-privileges:true",
                "--pids-limit",
                "64",
                "--memory",
                "512m",
                "--cpus",
                "1",
                "--mount",
                evidence_mount,
                "--entrypoint",
                "/opt/ocr/bin/python",
                candidate,
                "-I",
                "-B",
                "/qualification/qualification_relay.py",
                "--tls",
                "/evidence/tls",
            ).stdout.strip()
            containers.append(gateway)
            docker("network", "connect", tika_net, gateway)
            docker("network", "connect", gotenberg_net, gateway)
            docker("start", gateway)
            container(
                "acceptance",
                candidate,
                ["run"],
                network=front_net,
                mounts=[evidence_mount],
                extra=["--user", user],
            )
            summary.update(results(evidence / "test-results/qualification.trx"))
            summary["status"] = (
                "QUALIFICATION PASSED"
                if summary["all_formats_passed"] and summary["all_tests_passed"]
                else "QUALIFICATION FAILED"
            )
            exit_status = (
                0
                if summary["all_formats_passed"] and summary["all_tests_passed"]
                else 1
            )
    except (RuntimeError, OSError, ValueError, KeyError) as error:
        summary["error"] = str(error)
        if isinstance(error, ContainerStageError):
            summary["failed_stage"] = error.details
        summary.update(results(evidence / "test-results/qualification.trx"))
        exit_status = 1
    finally:
        for identifier in reversed(containers):
            if not owned("container", identifier, run_id):
                summary.setdefault("cleanup_errors", []).append(
                    "Ownership not proven: " + identifier
                )
                continue
            with (evidence / (identifier[:12] + "-container.log")).open("w") as log:
                docker("logs", identifier, log=log, check=False)
            removal = docker("rm", "-f", identifier, check=False)
            if removal.returncode:
                summary.setdefault("cleanup_errors", []).append(
                    "Owned container removal failed: " + identifier
                )
        for name in reversed(networks):
            if owned("network", name, run_id):
                removal = docker("network", "rm", name, check=False)
                if removal.returncode:
                    summary.setdefault("cleanup_errors", []).append(
                        "Owned network removal failed: " + name
                    )
            else:
                summary.setdefault("cleanup_errors", []).append(
                    "Network ownership not proven: " + name
                )
        if summary.get("cleanup_errors"):
            summary["status"] = "BLOCKED: owned test resource cleanup incomplete"
            exit_status = 1
        if previous is not None:
            try:
                after = baseline()
                unchanged = all(
                    after.get(identifier) == state
                    for identifier, state in previous.items()
                )
                summary["preexisting_containers_unchanged"] = unchanged
                if not unchanged:
                    summary["status"] = (
                        "BLOCKED: pre-existing runtime state changed; investigate external activity"
                    )
                    exit_status = 1
            except RuntimeError:
                summary["preexisting_containers_unchanged"] = "NOT VERIFIED"
                exit_status = 1
        (evidence / "summary.json").write_text(json.dumps(summary, indent=2) + "\n")
        print(json.dumps(summary, indent=2), flush=True)
    return exit_status


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    execution = parser.add_mutually_exclusive_group()
    execution.add_argument(
        "--run",
        action="store_true",
        help="Build and run only the owned isolated synthetic qualification resources",
    )
    execution.add_argument(
        "--office-smoke",
        action="store_true",
        help="Run only the real Fontconfig/LibreOffice DOCX regression; no build or application services",
    )
    parser.add_argument("--tika-image", default="apache/tika:3.3.1.0")
    parser.add_argument("--gotenberg-image", default="gotenberg/gotenberg:8.37")
    raise SystemExit(run(parser.parse_args()))
