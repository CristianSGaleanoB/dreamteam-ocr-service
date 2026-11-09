# OCR behavior guide (US019)

Executable specification of the OCR service, one test per baseline case. The
cases, inputs and the Paperless test each one reproduces are in
`paperless-ngx/src/paperless/tests/parsers/ocr-baseline.md`; ids are shared
(`OCR-nn`). Fixture hashes are checked before every case.

| File | Cases | What it specifies |
| --- | --- | --- |
| `OcrBehaviorTests.cs` | OCR-01..05 | The prioritized core: text and one/three-page archive, blank image, corrupt image, engine failure. |
| `OcrCases.cs` + `OcrCatalogTests.cs` | OCR-06..34, 37, 38 | One data row per case: every supported image format, digital/scanned/mixed/form/signed/encrypted/rotated/RTL PDFs, modes, page limits and the archive switch. |
| `OcrFailureTests.cs` | OCR-35, 36 | PDF rendering failure; supported media types are accepted and unsupported ones rejected before the engine runs. |
| `OcrEngineParametersTests.cs` | OCR-39..43 | Deterministic option-to-engine rules (`clean`, `clean-final`, `deskew`, `maxImagePixels`). |

To add a case, add a row to `OcrCases.All` and to the baseline table; the
theory picks it up. Assertions copy the Paperless ones and are not stronger:
ordered substrings (case-insensitive unless the baseline is case-sensitive),
absence of text, empty text, and "archive is a readable PDF" or "no archive".

The tests call the application port `IOcrProcessor` and `OcrEngineParameters.From`.
`OcrProcessor` and `OcrEngineParameters.From` are skeletons that throw
`NotImplementedException`; the implementation story replaces their bodies. The port
is an in-process design proposal, not an event schema. The asynchronous event
boundary is documented in `contracts/README.md`; this guide remains independent of
its transport. The byte-array representation, `OcrOptions` defaults and the
constructors are provisional and may evolve during implementation.

## Current RED

On 2026-10-22, with .NET SDK 10.0.402 on Windows and in the Linux container below,
the suite compiles with no warnings and runs: **56 failed, 0 passed**. This is a
**behavioral RED**. Reasons: 34 cases and 9 parameter rules fail with
`NotImplementedException`; OCR-04 and the two unsupported media types expect a
specific exception and get `NotImplementedException`; the 8 supported-media-type
cases expect no exception; OCR-05 and OCR-35 fail because the injected engine is
never invoked. Fixture SHA-256 checks pass before each case reaches the
processor. No GREEN or refactoring is claimed. The suite is outside
`OcrService.sln` and CI so the pipeline stays green until the implementation
exists; move it into the solution when the cases pass.

```powershell
$env:OCR_BASELINE_FIXTURES = (Resolve-Path '../paperless-ngx/src/paperless/tests/samples/tesseract').Path
& "$env:USERPROFILE/.dotnet/dotnet.exe" test tests/OcrService.Behavior.Guide/OcrService.Behavior.Guide.csproj
```

Restore packages first if needed. PdfPig 0.1.16 is pinned in the guide project
to open the archive and count pages; this does not establish PDF/A compliance.
OCR-04 proposes `OcrInvalidInputException` and OCR-36 proposes
`OcrUnsupportedMediaTypeException` as application-level categories: other
exceptions, such as an infrastructure failure, do not satisfy those tests.
OCR-05 and OCR-35 propose injecting a failing delegate and preserving its exception
or direct cause, distinct from invalid input. The delegate currently returns the
processor result type; a real engine boundary may have different outputs and
must be designed with the implementation. It is only a proposed seam, not
evidence of a running engine or its integration. Both the seam and failure
semantics must be agreed; Python exceptions are not the service contract.

Implement one case at a time: run it, watch it fail, write the smallest change
that passes it, then refactor with the suite green. Agree normalization before
comparing both implementations. The ACL, broker and MinIO are outside this work.
Fixtures come from Paperless.

## Docker local

Verified on 2026-10-22 on `linux/amd64` with SDK image
`mcr.microsoft.com/dotnet/sdk@sha256:747cbade5bfd918a175ac32f8f1d931edec2c7d0d5397a3de72eaef1ac1f66d2`.
The command restores packages over the network and ends with the same
56 behavioral failures. A fresh machine needs Docker, network access for the
image and NuGet restore, and the Paperless fixture checkout. ARM is unverified.

```powershell
$fixtureDir = (Resolve-Path '../paperless-ngx/src/paperless/tests/samples/tesseract').Path
docker run --rm --platform linux/amd64 `
  --mount "type=bind,source=$((Get-Location).Path),target=/src,readonly" `
  --mount "type=bind,source=$fixtureDir,target=/fixtures,readonly" `
  -e OCR_BASELINE_FIXTURES=/fixtures --entrypoint sh `
  mcr.microsoft.com/dotnet/sdk@sha256:747cbade5bfd918a175ac32f8f1d931edec2c7d0d5397a3de72eaef1ac1f66d2 -c `
  'mkdir -p /tmp/work && tar -C /src --exclude=.git --exclude=bin --exclude=obj -cf - . | tar -C /tmp/work -xf - && cd /tmp/work && dotnet test tests/OcrService.Behavior.Guide/OcrService.Behavior.Guide.csproj'
```

## SVC-2 construction and verification update (2026-11-04)

The processor now requires an `IOcrEngine` and the canonical validator. `GuideComposition`
replaces only construction/delegate fixtures and uses the independently qualified engine;
assertions, case IDs and baseline hashes are preserved. Existing three-argument processing
calls remain source-compatible. The broad catalog above is still outside the restricted G5
scope and was not run or made green by SVC-2. Its existing binary corpus is not assumed synthetic.
The 22 parameter cases passed; real G5 acceptance uses newly generated synthetic inputs in
`OcrService.Engine.Integration.Tests`, not those broader binary fixtures.

Historical commands above are not agent execution recipes. Agents use explicit ordinary-file
service-only copies, include the existing `.dockerignore`, omit metadata and build outputs,
and disable source-control queries/SourceLink. See the [SVC-2 evidence and actual commands](../../specs/overview.md#svc-2-restricted-g5-implementation-and-verification-2026-11-04).
