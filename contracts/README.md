# OCR event contract (US019)

The OCR boundary is asynchronous. Paperless communicates with its HTTP ACL; the
ACL and OCR worker communicate through Valkey/Redis Streams with Claim Check.
`POST /v1/ocr` and a JSON body containing Base64 document or archive bytes are
not part of this integration contract.

## Message flow

```text
Paperless -> HTTP ACL -> ocr.document-received.v1 -> OCR worker
OCR worker -> ocr.completed.v1 -> ACL -> Paperless
```

The ACL publishes `ocr.document-received.v1` after it has persisted the input
object. The worker reads `payload.objectKey`, verifies `payload.checksum`, and
never receives the document bytes in the stream. The worker publishes
`ocr.completed.v1`; an output archive is likewise represented by
`archiveObjectKey` and `archiveChecksum`, never by embedded bytes.

## Versioned local snapshot and green coverage

`events/` contains the versioned schemas and examples consumed by this service's
tests. They are the current `PaperlessAcl` v1 contract snapshot, copied here so
an isolated OCR checkout is reproducible. The OCR team owns keeping this snapshot
in sync with compatible `PaperlessAcl` v1 changes; a breaking change requires a
new versioned event contract, not a silent overwrite.

The local schemas explicitly set `additionalProperties: false` on envelope and
payload objects. That structurally rejects inline document or archive bytes such
as `content`, `documentBytes`, or archive bodies; object keys and checksums carry
binary artifacts. `extractedText` and processing metadata remain inline because
they are event data, not document/archive bytes.

`OcrService.EventContract.Tests` is GREEN and runs in `OcrService.sln`. It
validates both examples against the local schemas, including required fields,
primitive types, envelope constants, object references/checksums, job and
correlation continuity, every supported completion outcome (`SUCCESS`,
`EMPTY_TEXT`, `CORRUPT`, `UNSUPPORTED`, `TIMEOUT`), and invalid inline fields.

## Implementation guide status

`OcrService.Behavior.Guide` remains intentionally RED and excluded from the
solution/CI until an OCR engine exists. It is transport-independent: it guides
the worker's processing behavior and does not define the event transport. See
its README for the exact command and current RED expectation.

No worker, object storage adapter, Valkey/Redis adapter, or ACL is implemented
by these tests.
