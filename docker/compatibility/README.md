# Frozen runtime build input

`v4/prepare_image.py` is the exact historical helper extracted from the original
operational image `sha256:660f8c28d170ccbfc734802793910b33738a5b711b3f37bf53a6f219889daab8`.
It is not reconstructed from formatting or assumptions. Its SHA-256 is
`a59d3630eff038f00ea2e1e95267927a502b1b97ba22defb0c7dc6f113d8cc49`, matching the
unchanged `input_preparation.script_sha256` in
`../manifests/engine-manifest-image.compatibility-v4.json`.

The documented source remains in `src/OcrService.Infrastructure/Engines/prepare_image.py`.
The `multiformat` image stage checks the frozen manifest's raw-byte identity, the
artifact's raw-byte identity and executable AST equivalence with that documented
source before copying the exact v4 payload to its manifest-defined runtime path.
Only Python-recognized docstrings are removed from the AST comparison. Comments
are not AST nodes; executable string expressions, type comments and all other
program structure stay compared. Any functional difference fails the build and
requires review of a new compatibility identity rather than silent use of old logic.

Runtime byte/hash checks and the existing multiformat measurement remain enabled.
No historical manifest, event contract, snapshot or application source is changed.
The current documented multiformat preparation/extraction helpers are independently
measured by the existing deployment manifest. Source changes invalidate new measured
identities without changing already admitted work.

This AST comparison is a narrowly scoped structural gate, not a universal proof of
Python semantic equivalence. It excludes docstring values, source locations and
comments. Inspection of these four compared helpers found no use of `__doc__`,
`inspect.getdoc`, source introspection, `eval` or `exec`; their supported interface
is their existing CLI. The frozen runtime intentionally retains its historical
docstrings and bytes. Reassess that assumption if introspection is introduced.

Keep `v4/prepare_image.py`, this verifier and the manifest available together in
every source distribution. The Dockerfile-specific context and the source packager
include this directory; builds use these files directly and never recover a local
historical image. The image ID above records provenance only. Do not edit the frozen
copy or repin v4. An executable source change needs a separately reviewed versioned
compatibility identity and qualification; retain v4 for previously bound work.

The original, v2 and v3 manifests remain frozen and distinct. This v4 artifact does
not qualify an image against their different helper identities. Their configurations
and historical evidence remain available; do not apply them to an incompatible image.
