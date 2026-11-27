import importlib.util
import json
import os
from pathlib import Path
import sys

from cloud_onboarding import (
    accepted_policy,
    atomic_write,
    measured_pin,
    preparation_lock,
    resolve_image_id,
    validate_private,
)


def paperless_integration(dev):
    repository = Path(os.environ.get("SD6_PAPERLESS_REPOSITORY", str(dev.REPO.parent / "paperless-ngx"))).expanduser().resolve()
    script = repository / "scripts/docker/deployment.py"
    if not script.is_file():
        return None
    spec = importlib.util.spec_from_file_location("sd6_paperless_selection", script)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    binding = module.STATE / "integration.json"
    if not binding.exists():
        return None
    validate_private(dev, binding)
    if json.loads(binding.read_text())["ocr_state"] != str(dev.STATE):
        return None
    module.check(refresh_manifest=True)
    module.claim()
    return module


def running(dev, service):
    return dev.docker(*dev.compose_without_azure("ps", "-q", service)).decode().strip()


def scalar(dev, query):
    result = dev.docker(
        *dev.compose_without_azure(
            "exec",
            "-T",
            "ocr-db",
            "psql",
            "-U",
            "ocr_admin",
            "-d",
            "ocr",
            "-Atc",
            query,
        ),
        operation="OCR database recovery metadata query",
    )
    try:
        return int(result.strip())
    except ValueError:
        raise RuntimeError(
            "OCR database recovery metadata could not be verified; private output suppressed"
        ) from None


def require_idle(dev):
    if running(dev, "ocr-db") and scalar(
        dev,
        "SELECT count(*) FROM ocr_service.jobs WHERE state='leased' AND lease_until > clock_timestamp()",
    ):
        raise RuntimeError(
            "OCR executions are active; retry selection after their current steps finish",
        )


def require_paperless_idle(paperless):
    web = paperless.docker(*paperless.compose("ps", "-q", "webserver")).strip()
    if not web:
        return False
    active = paperless.docker(
        *paperless.compose(
            "exec",
            "-T",
            "webserver",
            "celery",
            "-A",
            "paperless",
            "inspect",
            "active",
            "--json",
        ),
    )
    try:
        tasks = json.loads(active)
    except ValueError:
        raise RuntimeError(
            "Cannot prove Paperless worker quiescence; application state preserved",
        ) from None
    if not isinstance(tasks, dict) or not tasks or any(tasks.values()):
        raise RuntimeError("Paperless tasks are active or unavailable; retry when idle")
    return True


def stop_applications(dev):
    require_idle(dev)
    paperless = paperless_integration(dev)
    if paperless is not None:
        require_paperless_idle(paperless)
        paperless.docker(*paperless.compose("stop", "acl", "webserver"))
    dev.docker(*dev.compose_without_azure("stop", "ocr-service", "ocr-converters"))
    print(
        "Application containers stopped; databases, brokers, IAM and persistent state preserved.",
    )


def verify_application_update(dev, config):
    require_idle(dev)
    worker = running(dev, "ocr-service")
    if not worker:
        return
    actual = (
        dev.docker("docker", "inspect", "--format", "{{.Image}}", worker)
        .decode()
        .strip()
    )
    intended = resolve_image_id(dev, config["services"]["ocr-service"]["image"])
    if actual != intended and scalar(
        dev,
        "SELECT (SELECT count(*) FROM ocr_service.jobs WHERE state <> 'completed') + "
        "(SELECT count(*) FROM ocr_service.outbox WHERE published_at IS NULL)",
    ):
        raise RuntimeError(
            "Unfinished work remains bound to the running image; drain it before application upgrades",
        )


def select_provider(dev, target, *, enable_cloud=False):
    dev.check()
    dev.claim()
    with preparation_lock(dev):
        target = dev.selected_provider() if target is None else target
        previous = dev.provider_selection()
        recovery = (
            dev.cloud_recovery_enabled()
            or target == "azure-document-intelligence"
            or enable_cloud
        )
        if recovery:
            accepted_policy(dev)
        config = dev.model(provider=target, recovery=recovery)
        if recovery:
            measured_pin(dev, config)
        local_model = dev.model(local_only=True)
        dev.measured_pin(local_model)
        if (target == "azure-document-intelligence" or enable_cloud) and (
            dev.example(dev.STATE / "azure.env")
            .get("CloudExecution__SubmissionPaused", "")
            .lower()
            != "true"
        ):
            raise RuntimeError("Pause new Azure submissions before selecting Azure")
        paperless = paperless_integration(dev)
        worker = running(dev, "ocr-service")
        transition = dev.STATE / "provider-transition.json"
        record = {"version": 1, "provider": target, "azure_recovery": recovery}
        if (
            previous == record
            and not enable_cloud
            and dev.provider_selection_path().exists()
            and not transition.exists()
        ):
            print("Provider selection already matches; configuration preserved.")
            return
        resume = {}
        if transition.exists():
            validate_private(dev, transition)
            resume = json.loads(transition.read_text())
        require_idle(dev)
        web = require_paperless_idle(paperless) if paperless is not None else False
        restart_worker = bool(worker) or resume.get("worker_running", False)
        restart_paperless = bool(web) or resume.get("paperless_running", False)
        atomic_write(
            transition,
            json.dumps(
                {
                    "version": 1,
                    "previous": previous,
                    "target": record,
                    "stage": "prepared",
                    "worker_running": restart_worker,
                    "paperless_running": restart_paperless,
                },
            )
            + "\n",
        )
        try:
            if web:
                paperless.docker(*paperless.compose("stop", "acl", "webserver"))
            if worker:
                dev.docker(*dev.compose_without_azure("stop", "ocr-service"))
            atomic_write(dev.STATE / "provider.json", json.dumps(record) + "\n")
            if paperless is not None:
                dev.run(
                    [
                        sys.executable,
                        str(paperless.REPO / "scripts/docker/integrate.py"),
                        "--refresh-provider",
                    ],
                )
            if restart_worker:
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
            if restart_paperless and paperless is not None:
                paperless.docker(
                    *paperless.compose(
                        "up",
                        "-d",
                        "--no-deps",
                        "--force-recreate",
                        "--no-build",
                        "--pull",
                        "never",
                        "--wait",
                        "acl",
                        "webserver",
                    ),
                    show=True,
                )
            transition.unlink()
        except (RuntimeError, OSError, ValueError):
            raise RuntimeError(
                "Provider transition incomplete; applications remain gated. Rerun the selection command; state, credentials and jobs are retained",
            ) from None
    print(
        "Selected "
        + target
        + ". Retained jobs keep their provider; Azure submission authorization is unchanged.",
    )


def require_stopped_applications(dev):
    paperless = paperless_integration(dev)
    if (
        running(dev, "ocr-service")
        or paperless is not None
        and any(
            paperless.docker(*paperless.compose("ps", "-q", service)).strip()
            for service in ("acl", "webserver")
        )
    ):
        raise RuntimeError(
            "Policy refresh requires stopped OCR/ACL applications; keep persistent infrastructure running",
        )


def prepare_policy_probe(dev):
    dev.check()
    dev.claim()
    require_stopped_applications(dev)
    if not running(dev, "g5-broker"):
        raise RuntimeError(
            "Owned g5-broker must be running; preserve/start persistent infrastructure first"
        )
    dev.docker(
        *dev.compose_without_azure(
            "up",
            "-d",
            "--no-deps",
            "--force-recreate",
            "--no-build",
            "--pull",
            "never",
            "--wait",
            "g5-broker",
        ),
        show=True,
        operation="prepare broker policy metadata identity",
    )
    print(
        "Broker policy probe identity prepared; persistent volume, credentials and delivery state retained. Applications remain stopped."
    )


def verify_policy_refresh(dev):
    existing_environment = (dev.STATE / "docker-owned").exists()
    dev.claim()
    if dev.selected_provider() != "local":
        raise RuntimeError("Select Local before explicitly refreshing cloud policy")
    require_stopped_applications(dev)
    if not running(dev, "ocr-db"):
        raise RuntimeError(
            "OCR database must be available for read-only recovery checks; keep infrastructure running",
        )
    count = scalar(
        dev,
        "SELECT (SELECT count(*) FROM ocr_service.jobs WHERE state <> 'completed') + "
        "(SELECT count(*) FROM ocr_service.provider_executions WHERE requires_review OR phase NOT IN ('result_ready','failed','terminal')) + "
        "(SELECT count(*) FROM ocr_service.outbox WHERE published_at IS NULL)",
    )
    if count:
        raise RuntimeError(
            "Recoverable or uncertain work remains; retain the original image/policy until recovery completes",
        )
    pristine = (
        not existing_environment
        and scalar(
            dev,
            "SELECT (SELECT count(*) FROM ocr_service.jobs) + "
            "(SELECT count(*) FROM ocr_service.provider_executions) + "
            "(SELECT count(*) FROM ocr_service.outbox)",
        )
        == 0
    )
    verify_empty_request_stream(dev, allow_missing=pristine)


def verify_request_group(command, stream, group, *, allow_missing=False):
    exists = command("EXISTS", stream)
    if type(exists) is not int or exists not in {0, 1}:
        raise RuntimeError("Broker stream existence cannot be verified")
    if not exists:
        if allow_missing:
            return
        raise RuntimeError(
            "Request stream missing in an existing environment; recovery review required"
        )
    length = command("XLEN", stream)
    groups = command("XINFO", "GROUPS", stream)
    if type(length) is not int or length < 0 or not isinstance(groups, list):
        raise RuntimeError("Broker stream metadata cannot be verified")
    try:
        records = []
        for row in groups:
            if isinstance(row, dict):
                record = row
            elif isinstance(row, list) and len(row) % 2 == 0:
                record = dict(zip(row[::2], row[1::2], strict=True))
                if len(record) * 2 != len(row):
                    raise ValueError()
            else:
                raise ValueError()
            records.append(record)
        matches = [row for row in records if row["name"] == group]
        if not matches:
            if allow_missing and length == 0 and not records:
                return
            raise RuntimeError(
                "Request group missing; retained or lost work requires recovery review"
            )
        if len(matches) != 1:
            raise ValueError()
        pending, lag = matches[0]["pending"], matches[0]["lag"]
        if type(pending) is not int or type(lag) is not int or min(pending, lag) < 0:
            raise ValueError()
    except (KeyError, TypeError, ValueError):
        raise RuntimeError(
            "Broker group state or unread lag cannot be verified safely"
        ) from None
    if pending or lag:
        raise RuntimeError(
            "Pending or unread requests remain; recover with the original image/policy"
        )


def verify_empty_request_stream(dev, *, allow_missing=False):
    broker = running(dev, "g5-broker")
    if not broker:
        raise RuntimeError(
            "Broker verification requires the running owned g5-broker; keep infrastructure running"
        )
    values = dev.example(dev.STATE / "ocr.env")
    password = dev.STATE / "inputs/worker/broker-password"
    validate_private(dev, password, transport="r--")
    image = resolve_image_id(dev)
    try:
        output = dev.docker(
            "docker",
            "run",
            "--rm",
            "--pull",
            "never",
            "-i",
            "--network",
            dev.PROJECT + "_g5",
            "--user",
            "1654:1654",
            "--read-only",
            "--cap-drop",
            "ALL",
            "--security-opt",
            "no-new-privileges:true",
            "--entrypoint",
            "/opt/ocr/bin/python",
            "--mount",
            f"type=bind,src={dev.STATE / 'inputs/public/ca.pem'},dst=/ca.pem,readonly",
            "--mount",
            f"type=bind,src={dev.REPO / 'scripts/docker/broker_policy_probe.py'},dst=/probe.py,readonly",
            "--env",
            "REQUEST_STREAM=" + values["Broker__RequestStream"],
            image,
            "-I",
            "-B",
            "/probe.py",
            data=password.read_bytes().strip() + b"\n",
            operation="cloud-policy broker metadata probe",
        )
        observed = json.loads(output)
        if not isinstance(observed, dict) or set(observed) != {
            "EXISTS",
            "XLEN",
            "XINFO",
        }:
            raise ValueError()
    except (RuntimeError, OSError, ValueError):
        raise RuntimeError(
            "Broker verification failed (TLS/authentication, network, probe permissions or tooling unavailable); "
            "with applications stopped, run cloud.sh prepare-policy-probe to apply the restricted probe identity. "
            "Retain the broker volume and private inputs. Private output suppressed",
        ) from None
    verify_request_group(
        lambda *parts: observed[parts[0]],
        values["Broker__RequestStream"],
        values["Broker__RequestGroup"],
        allow_missing=allow_missing,
    )
