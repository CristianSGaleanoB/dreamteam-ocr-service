# logs/

Centralized logs live in **Loki**, started by the observability stack in
`prototype/observability/`. Every container of the integrated stack ships its
stdout/stderr there through Alloy. Query them in Grafana → Explore → Loki, or
in the dashboards of folder **SD6**.

This folder holds exported snapshots used as evidence:

```bash
prototype/observability/export-logs.sh '{service="webserver"} |= "\"event\": \"ocr."' 60
```

Exports are Loki `query_range` JSON responses. Generated 64-hex secrets are
redacted before Loki stores them. Do not commit exports that contain document
content or personal data.
