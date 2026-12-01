"""Whole-system observability stack (Lab 9) driven by the scripts/docker chain.

States provisioned by setup.sh carry observability.env, and rerunning setup.sh adds
it to older states. up.sh then starts prototype/observability/docker-compose.yml as
its own Compose project, "<OCR project>-observability", after OCR and Search. It
never joins the OCR project, so OCR service-set guards, ownership claims and
retained resources stay unchanged.

The Grafana login is generated once and written to $STATE/grafana-login.txt (0600).
"""

import secrets

ENV = "observability.env"
LOGIN = "grafana-login.txt"
COMPOSE_FILE = "prototype/observability/docker-compose.yml"
OVERRIDE_FILE = "prototype/ci-cd/docker-compose.override.yml"
SERVICES = ["prometheus", "blackbox", "docker-stats", "loki", "alloy", "grafana"]
GRAFANA_URL = "http://127.0.0.1:3001"
PROMETHEUS_URL = "http://127.0.0.1:19090"


def enabled(dev):
    return (dev.STATE / ENV).is_file()


def ensure_inputs(dev):
    """Create the Grafana credential once; an existing one is never replaced."""
    if enabled(dev):
        return
    password = secrets.token_hex(16)
    dev.env_file(ENV, {"SD6_GRAFANA_ADMIN_PASSWORD": password})
    dev.write(
        LOGIN,
        f"Grafana: {GRAFANA_URL}\nusername: admin\npassword: {password}\n",
    )
    print("Observability enabled: Grafana login stored in " + str(dev.STATE / LOGIN))


def project(dev):
    return dev.PROJECT + "-observability"


def _iam_network(dev):
    """The OCR project's iam network: the one non-internal network every service joins."""
    names = (
        dev.docker(
            "docker",
            "network",
            "ls",
            "--filter",
            "label=com.docker.compose.project=" + dev.RESOURCE_PROJECT,
            "--filter",
            "label=com.docker.compose.network=iam",
            "--format",
            "{{.Name}}",
        )
        .decode()
        .split()
    )
    if len(names) != 1:
        raise RuntimeError("OCR iam network not found; start the OCR stack first")
    return names[0]


def compose(dev, *args, network=None):
    command = [
        "docker",
        "compose",
        "--env-file",
        str(dev.STATE / ENV),
        "-p",
        project(dev),
        "-f",
        str(dev.REPO / COMPOSE_FILE),
        "-f",
        str(dev.REPO / OVERRIDE_FILE),
    ]
    return command + list(args), {
        "SD6_OBS_IAM_NETWORK": network or _iam_network(dev),
        "SD6_OBS_CA_FILE": str(dev.STATE / "inputs/public/ca.pem"),
    }


def _run(dev, *args, show=False, network=None, operation="Observability operation"):
    command, overrides = compose(dev, *args, network=network)
    return dev.docker(
        *command,
        show=show,
        operation=operation,
        environment_overrides=overrides,
    )


def up(dev):
    if not enabled(dev):
        print(
            "NOTICE: observability not provisioned for this state; rerun setup.sh to enable it."
        )
        return
    _run(
        dev,
        "up",
        "-d",
        "--pull",
        "missing",
        "--wait",
        show=True,
        operation="Start observability stack",
    )
    print(
        f"Observability started: Grafana {GRAFANA_URL} (login in {dev.STATE / LOGIN}), "
        f"Prometheus {PROMETHEUS_URL}."
    )


def status(dev):
    if not enabled(dev):
        return
    for name in SERVICES:
        if not _run(dev, "ps", "-q", name).decode().strip():
            raise RuntimeError("Observability service not running: " + name)
    print(f"PASS: observability ({', '.join(SERVICES)}); Grafana {GRAFANA_URL}.")


def stop(dev):
    if enabled(dev):
        # Network resolution is not needed to stop, and OCR may already be stopped.
        _run(dev, "stop", show=True, network="unused", operation="Stop observability stack")
