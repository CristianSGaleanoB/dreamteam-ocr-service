# Service tools

| Project | Responsibility |
|---|---|
| [OcrService.Database.Migrate](OcrService.Database.Migrate/Program.cs) | Explicit one-shot OCR database migration executable; use its separate migration identity and approved configuration. The API does not run migrations. |
| [testing/OcrService.SyntheticHost](testing/OcrService.SyntheticHost/Program.cs) | Synthetic transport integration host supporting the existing `run`, `step` and `replay` probes. Used by the workspace's `paperless-ngx/tests/run_ocr_integration.py`. |
| [testing/OcrService.Messaging.TestHost](testing/OcrService.Messaging.TestHost/Program.cs) | Interrupted synthetic processor used by messaging lifecycle tests. |

`testing/` contains test utilities, not production service entry points. Projects
remain under `tools/` so they inherit the original root build settings, without
inheriting xUnit/package settings from `tests/Directory.Build.props`. Only their
physical paths and relative project references changed; assembly names and
namespaces are preserved. Do not manually relocate generated `bin/` or `obj/`.
