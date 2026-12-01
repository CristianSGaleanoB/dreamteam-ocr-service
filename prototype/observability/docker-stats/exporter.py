"""Per-container CPU and memory for Prometheus, read from the Docker API.

cAdvisor cannot identify containers on Docker Desktop's containerd image store
("failed to identify the read-write layer ID"), so it only reports host totals.
The Docker stats API, the source of ``docker stats``, works on Docker Desktop and
on Linux. Metric names follow cAdvisor, so dashboards do not depend on the source.

Standard library only; listens on :9417 and reads /var/run/docker.sock.
"""

import http.client
import json
import socket
from concurrent.futures import ThreadPoolExecutor
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

SOCKET = "/var/run/docker.sock"


class DockerConnection(http.client.HTTPConnection):
    def __init__(self):
        super().__init__("localhost", timeout=10)

    def connect(self):
        self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.sock.settimeout(10)
        self.sock.connect(SOCKET)


def docker(path):
    connection = DockerConnection()
    try:
        connection.request("GET", path)
        response = connection.getresponse()
        if response.status != 200:
            raise OSError(f"Docker API {path} returned {response.status}")
        return json.loads(response.read())
    finally:
        connection.close()


def label(value):
    return str(value).replace("\\", "\\\\").replace('"', '\\"').replace("\n", " ")


def sample(container):
    stats = docker(f"/containers/{container['Id']}/stats?stream=false&one-shot=true")
    labels = container.get("Labels") or {}
    tags = ",".join(
        f'{key}="{label(value)}"'
        for key, value in [
            ("name", container["Names"][0].lstrip("/")),
            ("container_label_com_docker_compose_project", labels.get("com.docker.compose.project", "")),
            ("container_label_com_docker_compose_service", labels.get("com.docker.compose.service", "")),
        ]
    )
    memory = stats.get("memory_stats") or {}
    usage = memory.get("usage", 0)
    detail = memory.get("stats") or {}
    # Same as cAdvisor/docker stats: usage minus reclaimable page cache.
    working_set = max(usage - detail.get("inactive_file", detail.get("total_inactive_file", 0)), 0)
    cpu_seconds = (stats.get("cpu_stats") or {}).get("cpu_usage", {}).get("total_usage", 0) / 1e9
    return [
        f"container_cpu_usage_seconds_total{{{tags}}} {cpu_seconds}",
        f"container_memory_working_set_bytes{{{tags}}} {working_set}",
        f"container_memory_usage_bytes{{{tags}}} {usage}",
        f"container_spec_memory_limit_bytes{{{tags}}} {memory.get('limit', 0)}",
    ]


def collect():
    containers = docker("/containers/json")
    lines = [
        "# TYPE container_cpu_usage_seconds_total counter",
        "# TYPE container_memory_working_set_bytes gauge",
        "# TYPE container_memory_usage_bytes gauge",
        "# TYPE container_spec_memory_limit_bytes gauge",
    ]
    with ThreadPoolExecutor(max_workers=8) as pool:
        for result in pool.map(lambda c: _safe(sample, c), containers):
            lines.extend(result)
    lines.append(f"docker_stats_containers {len(containers)}")
    return "\n".join(lines) + "\n"


def _safe(function, container):
    try:
        return function(container)
    except (OSError, ValueError, KeyError):
        return []  # A container that stopped mid-scrape is skipped, not fatal.


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path not in ("/metrics", "/health"):
            self.send_error(404)
            return
        try:
            body = (collect() if self.path == "/metrics" else "ok\n").encode()
            status = 200
        except OSError as error:
            body, status = f"docker unavailable: {error}\n".encode(), 503
        self.send_response(status)
        self.send_header("Content-Type", "text/plain; version=0.0.4")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


if __name__ == "__main__":
    ThreadingHTTPServer(("0.0.0.0", 9417), Handler).serve_forever()
