"""Frozen byte identity and documentation-only source equivalence remain separate gates."""
import importlib.util
from pathlib import Path
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("frozen_helper_verifier", ROOT / "docker/compatibility/verify_source.py")
verifier = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verifier)


class FrozenHelperTests(unittest.TestCase):
    def test_checked_in_payload_matches_frozen_manifest_and_current_source(self):
        verifier.verify(
            ROOT / "src/OcrService.Infrastructure/Engines/prepare_image.py",
            ROOT / "docker/compatibility/v4/prepare_image.py",
            ROOT / "docker/manifests/engine-manifest-image.compatibility-v4.json",
        )

    def test_only_recognized_docstrings_and_comments_are_ignored(self):
        old = b'def calculate(value):\n    return value + 1\n'
        documented = b'"""Module documentation."""\n# Explanation.\ndef calculate(value):\n    """Function documentation."""\n    return value + 1\n'
        self.assertEqual(verifier.executable_ast(old), verifier.executable_ast(documented))
        for changed in (
            b'def calculate(value):\n    return value + 2\n',
            b'def calculate(value):\n    value = value + 1\n    "executable string expression"\n    return value\n',
        ):
            self.assertNotEqual(verifier.executable_ast(old), verifier.executable_ast(changed))

    def test_raw_artifact_and_manifest_tampering_are_rejected(self):
        source = ROOT / "src/OcrService.Infrastructure/Engines/prepare_image.py"
        artifact = ROOT / "docker/compatibility/v4/prepare_image.py"
        manifest = ROOT / "docker/manifests/engine-manifest-image.compatibility-v4.json"
        with tempfile.TemporaryDirectory() as directory:
            changed = Path(directory) / "changed"
            changed.write_bytes(artifact.read_bytes() + b"\n# Even a comment changes frozen bytes.\n")
            with self.assertRaisesRegex(ValueError, "byte identity"):
                verifier.verify(source, changed, manifest)
            changed.write_bytes(manifest.read_bytes() + b"\n")
            with self.assertRaisesRegex(ValueError, "manifest identity"):
                verifier.verify(source, artifact, changed)

    def test_functional_source_change_cannot_silently_use_old_runtime_logic(self):
        source = ROOT / "src/OcrService.Infrastructure/Engines/prepare_image.py"
        with tempfile.TemporaryDirectory() as directory:
            changed = Path(directory) / "changed.py"
            changed.write_bytes(source.read_bytes() + b"\nFUNCTIONAL_CHANGE = True\n")
            with self.assertRaisesRegex(ValueError, "differs functionally"):
                verifier.verify(changed, ROOT / "docker/compatibility/v4/prepare_image.py", ROOT / "docker/manifests/engine-manifest-image.compatibility-v4.json")
