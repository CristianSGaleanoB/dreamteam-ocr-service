#!/usr/bin/env python3
"""Generate the SD6 Grafana dashboards (Lab 9) as provisioned JSON files.

Usage:
    python3 build_dashboards.py [output_dir]          write the dashboards
    python3 build_dashboards.py --check [output_dir]  verify they are up to date

The output directory defaults to the sibling ``dashboards/`` directory, which
Grafana provisions; writing there also removes ``*.json`` files this script no
longer produces. Output is deterministic (UTF-8, LF, trailing newline).

``--check`` is what CI runs: it fails when a committed dashboard differs from the
generated one, when a stale ``*.json`` is left behind, or when the Loki derived
field in ``provisioning/datasources/datasources.yml`` no longer uses the same
correlation-id pattern and Explore trace URL as the trace dashboard.
"""
import argparse
import json
from pathlib import Path
from urllib.parse import quote

GRAFANA_DIR = Path(__file__).resolve().parent
DEFAULT_OUTPUT_DIR = GRAFANA_DIR / "dashboards"
DATASOURCES_FILE = GRAFANA_DIR / "provisioning" / "datasources" / "datasources.yml"

PROM = {"type": "prometheus", "uid": "prometheus"}
LOKI = {"type": "loki", "uid": "loki"}

DASHBOARD_TAGS = ["sd6", "lab09"]
UP_VALUE_MAPPINGS = [{"type": "value", "options": {
    "0": {"text": "CAÍDO", "color": "red"}, "1": {"text": "OK", "color": "green"}}}]
UP_THRESHOLD_STEPS = [{"color": "red", "value": None}, {"color": "green", "value": 1}]

# Container names (Docker Compose "<project>-<service>-<replica>" minus the project).
OCR_APPLICATION = ("ocr-service", "ocr-converters")
OCR_CONTAINERS = OCR_APPLICATION + ("tika", "gotenberg", "ocr-db", "g5-broker")
SEARCH_APPLICATION = ("search-api", "elasticsearch")
SEARCH_CONTAINERS = SEARCH_APPLICATION + ("search-broker",)
MONOLITH_CONTAINER = "paperless-webserver-1"
ACL_CONTAINER = "paperless-acl-1"

# Loki stream selectors. Compose projects are named "<project>-observability" for
# this stack; Grafana logs every Loki query (including the searched id), so the
# trace must not read the observability project or it would find itself.
PAPERLESS = '{service="webserver"}'
ALL_STREAMS = '{project=~".+"}'
TRACE_STREAMS = '{project=~".+", project!~".+-observability"}'
DEFAULT_TIME_FROM = "now-6h"
TRACE_RANGE = {"from": DEFAULT_TIME_FROM, "to": "now"}

# Correlation ids. The trace dashboard selects lines carrying the key; Loki's derived
# field (datasources.yml) captures the UUID after it. Grafana evaluates the derived-field
# regex in the browser (JavaScript), so no inline flags: case is handled with classes.
CORRELATION_KEY_PATTERN = "[Cc]orrelation[_ ]?[Ii][Dd]"
UUID_PATTERN = "-".join(f"[0-9A-Fa-f]{{{size}}}" for size in (8, 4, 4, 4, 12))
CORRELATION_MATCHER_REGEX = rf"{CORRELATION_KEY_PATTERN}\W{{1,4}}({UUID_PATTERN})"

# Paperless writes json.dumps(record, sort_keys=True) inside a plain-text line.
PAYLOAD_PATTERN = r"(?P<payload>\{.*\})"
PAYLOAD_TEMPLATE = "{{.payload}}"

# Regexes (plain, unescaped) that flag error lines; each service family logs errors differently.
OCR_ERROR_PATTERN = r'(?i)("LogLevel":"(Error|Critical)"|exception|traceback)'
SEARCH_ERROR_PATTERN = "(?i)(fail|error|exception)"
SYSTEM_ERROR_PATTERN = r'(?i)("LogLevel":"(Error|Critical)"|\[ERROR\]|\bexception\b|traceback|fail: )'


# ---------------------------------------------------------------- LogQL helpers
def logql_string(value):
    """Quote `value` as a LogQL double-quoted string literal."""
    escaped = value.replace("\\", "\\\\").replace('"', '\\"')
    return f'"{escaped}"'


def line_contains(value):
    return f"|= {logql_string(value)}"


def line_matches(pattern):
    return f"|~ {logql_string(pattern)}"


def line_excludes(value):
    return f"!= {logql_string(value)}"


def pipe(*stages):
    return "".join(f" | {stage}" for stage in stages)


def line_format(template):
    return pipe(f"line_format {logql_string(template)}")


PAYLOAD_PARSER = pipe(f"regexp {logql_string(PAYLOAD_PATTERN)}", f"line_format {logql_string(PAYLOAD_TEMPLATE)}",
                      "json")


# The derived field opens Explore with the whole trace. An explicit Explore URL is used
# because an internal datasource link would leave the Loki editor's `expr` empty.
# Placeholder in the encoded URL: Grafana substitutes the captured id for it.
VALUE_TOKEN = "__VALUE_RAW__"
# Grafana expands "${...}" in provisioning files as an env var; "$$" keeps it literal.
VALUE_PLACEHOLDER = "$${__value.raw}"


def trace_explore_url():
    query = {"refId": "A", "expr": f"{TRACE_STREAMS} {line_contains(VALUE_TOKEN)}", "queryType": "range",
             "editorMode": "code", "datasource": LOKI}
    panes = {"a": {"datasource": LOKI["uid"], "queries": [query], "range": TRACE_RANGE}}
    encoded = quote(json.dumps(panes, separators=(",", ":")), safe="")
    return f"/explore?schemaVersion=1&panes={encoded}&orgId=1".replace(VALUE_TOKEN, VALUE_PLACEHOLDER)


DERIVED_FIELD_URL = trace_explore_url()


def field_filter(key, value):
    """Line filter for a JSON field written as `"key": "value"`."""
    return line_contains(f'"{key}": "{value}"')


def event_filter(event):
    return field_filter("event", event)


def count(event, *extra_filters):
    """Occurrences of a Paperless event over the dashboard time range."""
    filters = " ".join([event_filter(event), *extra_filters])
    return f"sum(count_over_time({PAPERLESS} {filters} [$__range]))"


def count_by(labels, event, interval="$__interval"):
    return (f"sum by ({labels}) (count_over_time({PAPERLESS} {event_filter(event)}"
            f"{PAYLOAD_PARSER} [{interval}]))")


def search_quantile(quantile, window):
    return (f"quantile_over_time({quantile}, {PAPERLESS} {event_filter('search.backend.selected')}"
            f"{PAYLOAD_PARSER} | unwrap duration_ms [{window}]) by (backend)")


def errors_in(selector, pattern=SYSTEM_ERROR_PATTERN, interval="$__interval"):
    return f"sum by (container) (count_over_time({selector} {line_matches(pattern)} [{interval}]))"


# ---------------------------------------------------------------- PromQL / container selectors
def containers_matching(names, label="name"):
    """Label matcher for any container whose name contains one of `names`."""
    return f'{label}=~".*({"|".join(names)}).*"'


def name_regex(pattern):
    return f'name=~"{pattern}"'


def instances_of(names):
    """Name matcher for the first replica of each service, whatever the Compose project."""
    return name_regex(f'(.*-)?({"|".join(names)})-1')


def cpu_by_name(matcher):
    return f"sum by (name) (rate(container_cpu_usage_seconds_total{{{matcher}}}[1m]))"


def cpu_total(matcher):
    return f"sum(rate(container_cpu_usage_seconds_total{{{matcher}}}[1m]))"


def memory_by_name(matcher):
    return f"sum by (name) (container_memory_working_set_bytes{{{matcher}}})"


# ---------------------------------------------------------------- panel builders
def grid(x, y, w, h):
    return {"x": x, "y": y, "w": w, "h": h}


def target(ds, ref_id, expr, **extra):
    return {"refId": ref_id, "datasource": ds, "expr": expr, **extra}


def row(title, y):
    return {"type": "row", "title": title, "gridPos": grid(0, y, 24, 1), "collapsed": False, "panels": []}


def text(title, content, pos):
    return {"type": "text", "title": title, "gridPos": pos, "options": {"mode": "markdown", "content": content}}


def stat_defaults(unit, color, mappings, thresholds):
    if thresholds is not None:
        return {"mappings": mappings, "color": {"mode": "thresholds"},
                "thresholds": {"mode": "absolute", "steps": thresholds}}
    return {"unit": unit, "color": {"mode": "fixed", "fixedColor": color}, "mappings": mappings, "noValue": "0"}


def stat(title, expr, pos, ds=LOKI, color="blue", desc="", unit="short", mappings=None, instant=True,
         thresholds=None, legend=None, text_mode="value", justify="auto", orientation="auto"):
    """Single-value tile; `thresholds` (color steps) replaces the fixed `color`."""
    query = {"queryType": "instant" if instant else "range"} if ds == LOKI else {"instant": instant}
    if legend is not None:
        query["legendFormat"] = legend
    return {
        "type": "stat", "title": title, "description": desc, "datasource": ds, "gridPos": pos,
        "targets": [target(ds, "A", expr, **query)],
        "fieldConfig": {"defaults": stat_defaults(unit, color, mappings or [], thresholds), "overrides": []},
        "options": {"reduceOptions": {"calcs": ["lastNotNull"], "fields": "", "values": False},
                    "colorMode": "background", "graphMode": "none", "textMode": text_mode,
                    "justifyMode": justify, "orientation": orientation},
    }


def health_stat(title, expr, pos):
    """One up/down tile per probed service, named by its labels."""
    return stat(title, expr, pos, ds=PROM, mappings=UP_VALUE_MAPPINGS, thresholds=UP_THRESHOLD_STEPS,
                legend="{{service}} ({{generation}})", text_mode="value_and_name", justify="center",
                orientation="vertical")


def series(title, targets, pos, ds=LOKI, unit="short", desc="", stack=False, draw="line"):
    kind = {"queryType": "range"} if ds == LOKI else {}
    return {
        "type": "timeseries", "title": title, "description": desc, "datasource": ds, "gridPos": pos,
        "targets": [target(ds, chr(65 + i), expr, legendFormat=legend, **kind)
                    for i, (expr, legend) in enumerate(targets)],
        "fieldConfig": {"defaults": {"unit": unit, "custom": {
            "drawStyle": draw, "lineWidth": 2, "fillOpacity": 25 if stack else 10, "showPoints": "never",
            "stacking": {"mode": "normal" if stack else "none", "group": "A"}}}, "overrides": []},
        "options": {"legend": {"displayMode": "table", "placement": "right", "calcs": ["lastNotNull", "max"]},
                    "tooltip": {"mode": "multi", "sort": "desc"}},
    }


def logs(title, expr, pos, max_lines=None):
    """Log list; `max_lines` caps what the panel requests from Loki."""
    limit = {"maxLines": max_lines} if max_lines is not None else {}
    return {
        "type": "logs", "title": title, "description": "", "datasource": LOKI, "gridPos": pos,
        "targets": [target(LOKI, "A", expr, queryType="range", **limit)],
        "options": {"showTime": True, "wrapLogMessage": True, "sortOrder": "Descending",
                    "enableLogDetails": True, "prettifyLogMessage": False, "dedupStrategy": "none"},
    }


def with_id(panel, number):
    """Ids are the panel's position in its dashboard; "id" follows "type" in the JSON."""
    return {"type": panel["type"], "id": number, **{key: value for key, value in panel.items() if key != "type"}}


def dashboard(uid, title, description, panels, variables=None, refresh="30s", time_from=DEFAULT_TIME_FROM):
    return {
        "uid": uid, "title": title, "description": description, "tags": DASHBOARD_TAGS,
        "timezone": "browser", "schemaVersion": 41, "version": 1, "editable": True, "refresh": refresh,
        "time": {"from": time_from, "to": "now"},
        "panels": [with_id(panel, number) for number, panel in enumerate(panels, start=1)],
        "templating": {"list": variables or []}, "annotations": {"list": []},
        "links": [{"type": "dashboards", "tags": ["sd6"], "asDropdown": True, "title": "SD6", "includeVars": False,
                   "keepTime": True}],
    }


# ---------------------------------------------------------------- 1. New vs legacy
def build_new_vs_legacy():
    lifecycle_events = line_matches(r'"event": "ocr\.(remote|backend|legacy|fallback)\.')
    ocr_events = line_matches(r'"event": "ocr\.')
    ocr_event_line = line_format(
        "{{.event}} backend={{.backend}} cohort={{.cohort}} reason={{.reason}} correlation_id={{.correlation_id}}")
    search_line = line_format(
        "{{.backend}} {{.operation}} {{.outcome}} {{.duration_ms}} ms correlation_id={{.correlation_id}}")
    new_services = instances_of(OCR_APPLICATION + SEARCH_APPLICATION)
    panels = [
        text("Cómo leer este tablero", (
            "**¿Quién hizo el trabajo: el servicio nuevo o el monolito legado?**\n\n"
            "Paperless decide en cada documento y en cada búsqueda. Para OCR deja un evento JSON en su log "
            "(`ocr.backend.selected` = servicio nuevo, `ocr.legacy.selected` = OCR legado dentro de Paperless). "
            "Para búsqueda emite `search.backend.selected` con `backend` = `search-service` (nuevo) o `tantivy` (legado). "
            "Los números cubren el rango de tiempo elegido arriba a la derecha."), grid(0, 0, 24, 3)),
        row("OCR: ¿servicio nuevo o legado?", 3),
        stat("OCR terminado en el servicio nuevo",
             count("ocr.processing.completed", field_filter("backend", "remote")),
             grid(0, 4, 6, 4), color="green",
             desc="Documentos cuyo OCR terminó en el ocr-service (ocr.processing.completed, backend=remote)."),
        stat("OCR terminado en el legado",
             count("ocr.processing.completed", field_filter("backend", "legacy")),
             grid(6, 4, 6, 4), color="orange",
             desc="Documentos cuyo OCR terminó dentro de Paperless (ocr.processing.completed, backend=legacy)."),
        stat("Fallback a legado", count("ocr.fallback.activated"), grid(12, 4, 6, 4), color="yellow",
             desc="El servicio nuevo no estaba disponible antes de registrar el trabajo y se usó el legado una vez."),
        stat("Fallos del servicio nuevo", count("ocr.remote.failed"), grid(18, 4, 6, 4), color="red",
             desc="Fallos del ocr-service (incluye los que activaron fallback o quedaron en recuperación)."),
        series("Documentos procesados por destino",
               [(count_by("backend, cohort", "ocr.processing.completed"), "{{backend}} · {{cohort}}")],
               grid(0, 8, 12, 8), stack=True, draw="bars",
               desc="remote = servicio nuevo; legacy = OCR dentro de Paperless. i8-g4-upload = subida; i7-reprocess = reproceso."),
        series("Ciclo de vida y desvíos",
               [(f"sum by (event) (count_over_time({PAPERLESS} {lifecycle_events}{PAYLOAD_PARSER} [$__interval]))",
                 "{{event}}")],
               grid(12, 8, 12, 8), stack=True, draw="bars",
               desc="started → materialized → completed en el servicio nuevo; selected/fallback/failed muestran decisiones y desvíos."),
        logs("Últimos eventos de OCR (decisión, fallos, recuperación)",
             f"{PAPERLESS} {ocr_events}{PAYLOAD_PARSER}{ocr_event_line}", grid(0, 16, 24, 8)),
        row("Búsqueda: ¿search-service o Tantivy (legado)?", 24),
        stat("Búsquedas en search-service",
             count("search.backend.selected", field_filter("backend", "search-service")),
             grid(0, 25, 6, 4), color="green", desc="Consultas que Paperless delegó en el servicio nuevo vía ACL."),
        stat("Búsquedas en Tantivy (legado)",
             count("search.backend.selected", field_filter("backend", "tantivy")),
             grid(6, 25, 6, 4), color="orange", desc="Consultas resueltas por el índice interno de Paperless."),
        stat("Búsquedas fallidas", count("search.backend.selected", field_filter("outcome", "failed")),
             grid(12, 25, 6, 4), color="red", desc="Delegaciones que terminaron en error controlado (503/400)."),
        stat("p95 de búsqueda (ms)", search_quantile(0.95, "$__range"), grid(18, 25, 6, 4), color="purple",
             unit="ms"),
        series("Búsquedas por motor y operación",
               [(count_by("backend, operation", "search.backend.selected"), "{{backend}} · {{operation}}")],
               grid(0, 29, 12, 8), stack=True, draw="bars"),
        series("Tiempo de respuesta de búsqueda (p50 / p95)", [
            (search_quantile(0.5, "$__interval"), "p50 {{backend}}"),
            (search_quantile(0.95, "$__interval"), "p95 {{backend}}")],
               grid(12, 29, 12, 8), unit="ms"),
        logs("Últimas búsquedas",
             f"{PAPERLESS} {event_filter('search.backend.selected')}{PAYLOAD_PARSER}{search_line}",
             grid(0, 37, 24, 8)),
        row("Carga real en cada lado", 45),
        series("CPU: servicios nuevos vs monolito", [
            (cpu_total(new_services), "servicios nuevos (OCR + Search)"),
            (cpu_total(name_regex(MONOLITH_CONTAINER)), "monolito Paperless"),
            (cpu_total(name_regex(ACL_CONTAINER)), "ACL (puente)")],
               grid(0, 46, 24, 8), ds=PROM, unit="percentunit",
               desc="Si el servicio nuevo hace el trabajo, su CPU sube al procesar documentos; si no, sube la del monolito."),
    ]
    return dashboard(
        "sd6-new-vs-legacy", "SD6 · Nuevo vs legado",
        "Shows whether the new OCR/Search services or the legacy Paperless paths did the work.", panels)


# ---------------------------------------------------------------- 2. OCR, Search and system
def container_variable():
    query = 'label_values(container_memory_working_set_bytes{name!=""}, name)'
    return {
        "type": "query", "name": "container", "label": "Contenedor", "datasource": PROM, "refresh": 2,
        "query": {"query": query, "refId": "v"}, "definition": query,
        "includeAll": True, "multi": True, "allValue": ".+", "current": {"text": "All", "value": "$__all"},
    }


def build_system():
    ocr_matcher = containers_matching(OCR_CONTAINERS)
    search_matcher = containers_matching(SEARCH_CONTAINERS)
    ocr_logs = "{" + containers_matching(OCR_APPLICATION, label="container") + "}"
    search_logs = "{" + containers_matching(SEARCH_CONTAINERS, label="container") + "}"
    selected_containers = name_regex("$container")
    panels = [
        row("Salud y tiempo de respuesta", 0),
        health_stat("Estado por servicio", "probe_success", grid(0, 1, 24, 4)),
        series("Tiempo de respuesta del health check", [("probe_duration_seconds", "{{service}}")],
               grid(0, 5, 12, 8), ds=PROM, unit="s"),
        series("Disponibilidad (últimos 5 min)", [("avg_over_time(probe_success[5m])", "{{service}}")],
               grid(12, 5, 12, 8), ds=PROM, unit="percentunit"),
        row("OCR", 13),
        series("CPU · OCR", [(cpu_by_name(ocr_matcher), "{{name}}")], grid(0, 14, 8, 8), ds=PROM,
               unit="percentunit"),
        series("Memoria · OCR", [(memory_by_name(ocr_matcher), "{{name}}")], grid(8, 14, 8, 8), ds=PROM,
               unit="bytes"),
        series("Errores en logs · OCR", [(errors_in(ocr_logs, OCR_ERROR_PATTERN), "{{container}}")],
               grid(16, 14, 8, 8), draw="bars"),
        row("Search", 22),
        series("CPU · Search", [(cpu_by_name(search_matcher), "{{name}}")], grid(0, 23, 8, 8), ds=PROM,
               unit="percentunit"),
        series("Memoria · Search", [(memory_by_name(search_matcher), "{{name}}")], grid(8, 23, 8, 8), ds=PROM,
               unit="bytes"),
        series("Errores en logs · Search", [(errors_in(search_logs, SEARCH_ERROR_PATTERN), "{{container}}")],
               grid(16, 23, 8, 8), draw="bars"),
        row("Todo el sistema", 31),
        series("CPU por contenedor", [(cpu_by_name(selected_containers), "{{name}}")], grid(0, 32, 12, 9),
               ds=PROM, unit="percentunit"),
        series("Memoria por contenedor", [(memory_by_name(selected_containers), "{{name}}")],
               grid(12, 32, 12, 9), ds=PROM, unit="bytes"),
        series("Volumen de logs por proyecto",
               [(f"sum by (project) (count_over_time({ALL_STREAMS} [$__interval]))", "{{project}}")],
               grid(0, 41, 12, 8), stack=True, draw="bars"),
        series("Líneas con error por contenedor", [(errors_in(ALL_STREAMS), "{{container}}")],
               grid(12, 41, 12, 8), stack=True, draw="bars"),
        logs("Errores recientes en todo el sistema", f"{ALL_STREAMS} {line_matches(SYSTEM_ERROR_PATTERN)}",
             grid(0, 49, 24, 10)),
    ]
    return dashboard(
        "sd6-system", "SD6 · OCR, Search y sistema",
        "Health, response time, CPU, memory and log errors for OCR, Search and every container.",
        panels, [container_variable()])


# ---------------------------------------------------------------- 3. Correlation trace
# No templating variables: a textbox control freezes the browser tab on Grafana 12.x.
# The list shows one compact line per request (the entry event Paperless logs); the
# full multi-service detail lives behind the "Rastrear petición" derived-field link,
# because rendering every service's long JSON lines freezes the browser.
MAX_TRACE_ROWS = 200
HEALTH_PROBE = "/health"
ENTRY_EVENT_TEMPLATE = (
    "{{.event}} backend={{.backend}}{{if .operation}} operation={{.operation}}{{end}}"
    "{{if .cohort}} cohort={{.cohort}}{{end}}{{if .outcome}} outcome={{.outcome}}{{end}}"
    "{{if .duration_ms}} {{.duration_ms}} ms{{end}} correlation_id={{.correlation_id}}")


def build_trace():
    entry_events = f"{PAPERLESS} {line_matches(CORRELATION_KEY_PATTERN)}{PAYLOAD_PARSER}{line_format(ENTRY_EVENT_TEMPLATE)}"
    real_requests = f"{TRACE_STREAMS} {line_matches(CORRELATION_KEY_PATTERN)} {line_excludes(HEALTH_PROBE)}"
    panels = [
        text("Rastreo de una petición", (
            "Cada línea de abajo es una petición que Paperless registró con su **correlation_id**. "
            "El ID es un enlace **Rastrear petición**: al pulsarlo se abre Explore con todas las líneas de "
            "log de todos los contenedores que mencionan ese ID, en orden: Paperless → ACL → ocr-service / "
            "search-api. Lo mismo vale para cualquier correlation_id en cualquier log. "
            "Es el trazado distribuido básico del laboratorio, construido sobre los IDs de correlación que "
            "el sistema ya propaga. El stack de observabilidad se excluye del rastreo, porque Grafana "
            "registra sus propias consultas."), grid(0, 0, 24, 3)),
        series("Peticiones con correlation_id por contenedor",
               [(f"sum by (container) (count_over_time({real_requests} [$__interval]))", "{{container}}")],
               grid(0, 3, 24, 7), stack=True, draw="bars",
               desc="Qué servicios participan en las peticiones que llevan un correlation_id (sin health checks)."),
        logs("Peticiones recientes con correlation_id", entry_events, grid(0, 10, 24, 16), max_lines=MAX_TRACE_ROWS),
    ]
    return dashboard(
        "sd6-trace", "SD6 · Rastreo por correlation_id",
        "Follows one request across Paperless, the ACL and the microservices through its correlation ID.",
        panels, refresh="")


# ---------------------------------------------------------------- output and checks
DASHBOARDS = {
    "sd6-new-vs-legacy.json": build_new_vs_legacy,
    "sd6-system.json": build_system,
    "sd6-trace.json": build_trace,
}


def render(dashboard_json):
    return (json.dumps(dashboard_json, ensure_ascii=False, indent=2) + "\n").encode("utf-8")


def stale_files(output_dir):
    return sorted(path for path in output_dir.glob("*.json") if path.name not in DASHBOARDS)


def write_dashboards(output_dir):
    output_dir.mkdir(parents=True, exist_ok=True)
    for filename, build in DASHBOARDS.items():
        (output_dir / filename).write_bytes(render(build()))
    if output_dir.resolve() == DEFAULT_OUTPUT_DIR:
        for path in stale_files(output_dir):
            path.unlink()


def dashboard_problems(output_dir):
    problems = [f"stale dashboard: {path.name}" for path in stale_files(output_dir)] if output_dir.is_dir() else []
    for filename, build in DASHBOARDS.items():
        path = output_dir / filename
        if not path.is_file():
            problems.append(f"missing dashboard: {filename}")
        elif path.read_bytes() != render(build()):
            problems.append(f"out of date: {filename} (run build_dashboards.py)")
    return problems


def datasource_problems():
    committed = DATASOURCES_FILE.read_text(encoding="utf-8")
    expected = {"matcherRegex": CORRELATION_MATCHER_REGEX, "url": DERIVED_FIELD_URL}
    return [f"{DATASOURCES_FILE.name}: derived-field {key} must be exactly {value}"
            for key, value in expected.items() if f"{key}: '{value}'" not in committed]


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("output_dir", nargs="?", type=Path, default=DEFAULT_OUTPUT_DIR,
                        help="dashboards directory (default: %(default)s)")
    parser.add_argument("--check", action="store_true", help="verify instead of writing; exit 1 on any problem")
    args = parser.parse_args()
    if not args.check:
        write_dashboards(args.output_dir)
        print(f"wrote {len(DASHBOARDS)} dashboards to {args.output_dir}")
        return
    problems = dashboard_problems(args.output_dir) + datasource_problems()
    for problem in problems:
        print(problem)
    if problems:
        raise SystemExit(1)
    print("dashboards and datasource link are up to date")


if __name__ == "__main__":
    main()
