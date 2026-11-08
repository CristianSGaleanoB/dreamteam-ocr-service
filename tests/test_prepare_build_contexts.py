import importlib.util
import os
import stat
import tempfile
import unittest
from pathlib import Path

module_path = Path(__file__).resolve().parents[1] / "docker/prepare-build-contexts.py"
module_spec = importlib.util.spec_from_file_location("prepare_build_contexts", module_path)
packager = importlib.util.module_from_spec(module_spec)
module_spec.loader.exec_module(packager)


class BuildContextPermissionsTests(unittest.TestCase):
    def test_private_umask_preserves_traversable_source_directories(self):
        with tempfile.TemporaryDirectory() as root:
            root = Path(root)
            source = root / "source"
            (source / "etc").mkdir(parents=True)
            source.chmod(0o755)
            (source / "etc").chmod(0o755)
            config = source / "etc/config"
            config.write_text("public configuration\n")
            config.chmod(0o644)
            (source / ".env").write_text("synthetic-private-sentinel\n")
            target = root / "private-build/context"
            prior_umask = os.umask(0o077)
            try:
                packager.copy_source(source, target)
            finally:
                os.umask(prior_umask)
            self.assertEqual(stat.S_IMODE(target.parent.stat().st_mode), 0o700)
            self.assertEqual(stat.S_IMODE(target.stat().st_mode), 0o755)
            self.assertEqual(stat.S_IMODE((target / "etc").stat().st_mode), 0o755)
            self.assertEqual(stat.S_IMODE((target / "etc/config").stat().st_mode), 0o644)
            self.assertEqual((target / "etc/config").read_bytes(), config.read_bytes())
            self.assertFalse((target / ".env").exists())

    def test_preserves_executable_files_and_source_directory_restrictions(self):
        with tempfile.TemporaryDirectory() as root:
            root = Path(root)
            source = root / "source"
            source.mkdir(mode=0o750)
            source.chmod(0o750)
            executable = source / "run"
            executable.write_text("#!/bin/sh\nexit 0\n")
            executable.chmod(0o755)
            target = root / "context"
            packager.copy_source(source, target)
            self.assertEqual(stat.S_IMODE(target.stat().st_mode), 0o750)
            self.assertEqual(stat.S_IMODE((target / "run").stat().st_mode), 0o755)


if __name__ == "__main__":
    unittest.main()
