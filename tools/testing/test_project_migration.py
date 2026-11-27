"""Project identity and reversible metadata migration; Docker access is simulated."""
import contextlib
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
WORKSPACE = ROOT.parent


def load(repository, filename, name):
    path = repository / "scripts/docker" / filename
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


class ProjectIdentityTests(unittest.TestCase):
    def test_rejected_in_repository_state_does_not_create_a_lock_artifact(self):
        from operation_lock import locked
        with tempfile.TemporaryDirectory() as directory:
            repository=Path(directory)
            with self.assertRaisesRegex(RuntimeError,"outside the repository"):
                with locked(repository/"private",repository):
                    self.fail("Source-tree state must be rejected")
            self.assertEqual(list(repository.iterdir()),[])

    def test_new_defaults_and_saved_projects_do_not_rewrite_private_state(self):
        for repo, prefix, default in (("ocr-service", "OCR", "ocr"), ("paperless-ngx", "PAPERLESS", "paperless")):
            repository = WORKSPACE / repo
            if not repository.is_dir():
                continue
            with self.subTest(repo=repo), tempfile.TemporaryDirectory() as directory:
                state = Path(directory)
                environment = {k:v for k,v in os.environ.items() if not k.startswith("SD6_")}
                environment["SD6_" + prefix + "_STATE"] = str(state)
                with patch.dict(os.environ, environment, clear=True):
                    fresh = load(repository, "deployment.py", "fresh_" + prefix)
                self.assertEqual(fresh.PROJECT, default)
                ready = {"repository":str(repository), "project":"sd6-" + default + "-dev", "files":{}}
                content = json.dumps(ready).encode()
                (state / "ready.json").write_bytes(content)
                with patch.dict(os.environ, environment, clear=True):
                    saved = load(repository, "deployment.py", "saved_" + prefix)
                self.assertEqual(saved.PROJECT, ready["project"])
                self.assertEqual((state / "ready.json").read_bytes(), content)
                for folder in ("dev", "docker"):
                    result = subprocess.run(
                        [str(repository / "scripts" / folder / "paths.sh")],
                        cwd="/tmp", env=environment, capture_output=True, text=True,
                    )
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual(result.stdout.strip(), str(state))
                with patch.dict(os.environ, dict(environment, **{"SD6_" + prefix + "_PROJECT":"other"}), clear=True):
                    conflicting = load(repository, "deployment.py", "conflicting_" + prefix)
                with self.assertRaisesRegex(RuntimeError, "different Compose project"):
                    conflicting.check()
                self.assertEqual((state / "ready.json").read_bytes(), content)


class ProjectMigrationTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.state = Path(self.temp.name)
        self.module = load(ROOT, "project_migration.py", "migration_fixture")
        self.original_connector = json.dumps({"project":"old", "django_client_secret":"synthetic-unchanged-secret"}).encode()
        (self.state / "connector.json").write_bytes(self.original_connector)
        self.original_ready = json.dumps({"project":"old", "files":{"connector.json":hashlib.sha256(self.original_connector).hexdigest()}}).encode()
        (self.state / "ready.json").write_bytes(self.original_ready)
        self.running = False
        self.foreign = False
        self.target_exists = False
        self.commands = []
        self.dev = SimpleNamespace(STATE=self.state, PROJECT="old", RESOURCE_PROJECT="old", RESOURCE_VOLUMES=["database"], RESOURCE_NETWORKS=["internal"], check=lambda:None, docker=self.docker)

    def docker(self, *args):
        self.commands.append(args)
        if "inspect" in args:
            return json.dumps([{"Labels":{"com.sd6.state":"foreign" if self.foreign else str(self.state), "com.docker.compose.project":"old"}}]).encode()
        if args[1] == "ps":
            return b"running" if self.running else b""
        return b"exists" if self.target_exists else b""

    def migrate(self, apply=False):
        with contextlib.redirect_stdout(io.StringIO()):
            self.module.migrate(self.dev, "new", apply)

    def test_plan_is_read_only_and_never_mutates_docker(self):
        before = {p.name:p.read_bytes() for p in self.state.iterdir()}
        self.migrate()
        self.assertEqual(before, {p.name:p.read_bytes() for p in self.state.iterdir()})
        self.assertTrue(all(c[2] in ("inspect", "ls") for c in self.commands))

    def test_live_source_and_existing_target_are_refused_without_metadata_changes(self):
        for live, target in ((True,False),(False,True)):
            with self.subTest(live=live,target=target):
                self.running, self.target_exists = live, target
                with self.assertRaises(RuntimeError):
                    self.migrate(True)
                self.assertEqual((self.state / "ready.json").read_bytes(), self.original_ready)
                self.assertFalse((self.state / "project-migration.json").exists())

    def test_foreign_resources_cannot_be_adopted(self):
        self.foreign = True
        with self.assertRaisesRegex(RuntimeError, "ownership"):
            self.migrate(True)
        self.assertEqual((self.state / "ready.json").read_bytes(), self.original_ready)

    def test_apply_preserves_secrets_and_rollback_restores_original_bytes(self):
        self.migrate(True)
        ready = json.loads((self.state / "ready.json").read_text())
        connector = json.loads((self.state / "connector.json").read_text())
        self.assertEqual((ready["project"],ready["retained_project"]), ("new","old"))
        self.assertEqual(connector["django_client_secret"], "synthetic-unchanged-secret")
        self.assertEqual(connector["network_project"], "old")
        for name, digest in ready["files"].items():
            self.assertEqual(hashlib.sha256((self.state/name).read_bytes()).hexdigest(),digest)
        self.assertEqual((self.state/"project-migration-backup").stat().st_mode & 0o777,0o700)
        with contextlib.redirect_stdout(io.StringIO()):
            self.module.rollback(self.dev)
        self.assertEqual((self.state/"ready.json").read_bytes(),self.original_ready)
        self.assertEqual((self.state/"connector.json").read_bytes(),self.original_connector)
        self.assertFalse((self.state/"retained-resources.env").exists())

    def test_corrupt_backup_blocks_rollback_and_preserves_current_metadata(self):
        self.migrate(True)
        before = (self.state/"ready.json").read_bytes()
        (self.state/"project-migration-backup/ready.json").write_bytes(b"corrupt")
        with self.assertRaisesRegex(RuntimeError, "integrity"):
            self.module.rollback(self.dev)
        self.assertEqual((self.state/"ready.json").read_bytes(),before)

    def test_interrupted_metadata_switch_can_restore_original_bytes(self):
        write = self.module.atomic_write
        def fail_ready(path, content):
            if path == self.state / "ready.json":
                raise OSError("synthetic interrupted transaction")
            return write(path, content)
        with patch.object(self.module, "atomic_write", side_effect=fail_ready):
            with self.assertRaises(OSError):
                self.migrate(True)
        self.assertEqual(json.loads((self.state/"project-migration.json").read_text())["phase"],"pending")
        with contextlib.redirect_stdout(io.StringIO()):
            self.module.rollback(self.dev)
        self.assertEqual((self.state/"ready.json").read_bytes(),self.original_ready)
        self.assertEqual((self.state/"connector.json").read_bytes(),self.original_connector)

    def test_running_volume_consumer_blocks_a_metadata_switch(self):
        original = self.dev.docker
        self.dev.docker = lambda *args: b"foreign-writer" if any(str(x).startswith("volume=") for x in args) else original(*args)
        with self.assertRaisesRegex(RuntimeError, "running consumer"):
            self.migrate(True)
        self.assertEqual((self.state/"ready.json").read_bytes(),self.original_ready)

    def test_paired_application_must_be_stopped_and_not_locked(self):
        from operation_lock import locked
        peer=self.state/"peer";peer.mkdir(mode=0o700)
        (peer/"ready.json").write_text(json.dumps({"project":"paired"}))
        (self.state/"integration.json").write_text(json.dumps({"ocr_state":str(peer)}))
        self.dev.COMPONENT="paperless"
        with locked(peer):
            with self.assertRaisesRegex(RuntimeError, "Another deployment operation"):
                with self.module.paired_guard(self.dev):
                    self.fail("A locked peer must not permit migration")
        self.running=True
        with self.assertRaisesRegex(RuntimeError, "Stop both"):
            with self.module.paired_guard(self.dev):
                self.fail("A running peer must not permit migration")

    def test_interrupted_rollback_is_explicit_and_retryable(self):
        self.migrate(True)
        write=self.module.atomic_write
        def fail_connector(path,content):
            if path == self.state/"connector.json":
                raise OSError("synthetic restore interruption")
            return write(path,content)
        with patch.object(self.module,"atomic_write",side_effect=fail_connector):
            with self.assertRaises(OSError):
                self.module.rollback(self.dev)
        self.assertEqual(json.loads((self.state/"project-migration.json").read_text())["phase"],"restoring")
        with contextlib.redirect_stdout(io.StringIO()):
            self.module.rollback(self.dev)
        self.assertEqual((self.state/"ready.json").read_bytes(),self.original_ready)
        self.assertEqual((self.state/"connector.json").read_bytes(),self.original_connector)


class BuildContextTests(unittest.TestCase):
    def test_retained_resource_overlays_preserve_cross_project_networks(self):
        cases = (
            ("paperless-ngx", ["data","media","pgdata","redisdata","export","consume"], ["default","connector","ocr-g5","ocr-iam"]),
            ("ocr-service", ["ocr-database","g5-broker-data","iam-data"], ["iam","g5","ocr-database","iam-database","conversion","tika-conversion","gotenberg-conversion"]),
        )
        for repo, volumes, networks in cases:
            with self.subTest(repo=repo), tempfile.TemporaryDirectory() as directory:
                base=Path(directory)/"base.json"
                base.write_text(json.dumps({
                    "services":{"probe":{"image":"synthetic:unused","networks":networks,"volumes":[name+":/"+name for name in volumes]}},
                    "volumes":{name:{"labels":{"test":"prior"}} for name in volumes},
                    "networks":{name:{"internal":True,"labels":{"test":"prior"},"ipam":{"config":[{"subnet":"10.250.0.0/28"}]}} for name in networks},
                }))
                environment=Path(directory)/"compose.env"
                environment.write_text("SD6_RETAINED_PROJECT=old-owner\nSD6_OCR_G5_NETWORK=old-ocr_g5\nSD6_OCR_IAM_NETWORK=old-ocr_iam\n")
                overlay=WORKSPACE/repo/"docker/compose/compose.retained-resources.yaml"
                result=subprocess.run(["docker","compose","--env-file",str(environment),"-p","new-owner","-f",str(base),"-f",str(overlay),"config","--format","json"],capture_output=True,text=True)
                self.assertEqual(result.returncode,0,result.stderr)
                model=json.loads(result.stdout)
                self.assertEqual(set(model["networks"]),set(networks))
                for kind in ("volumes","networks"):
                    for name,value in model[kind].items():
                        expected={"ocr-g5":"old-ocr_g5","ocr-iam":"old-ocr_iam"}.get(name,"old-owner_"+name)
                        self.assertTrue(value["external"])
                        self.assertEqual(value["name"],expected)
                        self.assertFalse(any(value.get(key) for key in ("ipam","internal","labels")))

    def test_packaging_preserves_runtime_bin_and_excludes_dotnet_output(self):
        spec = importlib.util.spec_from_file_location("context_fixture", ROOT/"docker/prepare-build-contexts.py")
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        with tempfile.TemporaryDirectory() as directory:
            base=Path(directory);source=base/"input";output=base/"output"
            runtime=source/"docker/rootfs/usr/local/bin";runtime.mkdir(parents=True)
            (runtime/"deduplicate.py").write_text("synthetic runtime helper")
            build=source/"src/Component/bin";build.mkdir(parents=True)
            (build/"generated.dll").write_bytes(b"synthetic output")
            module.copy_source(source,output)
            self.assertEqual((output/"docker/rootfs/usr/local/bin/deduplicate.py").read_text(),"synthetic runtime helper")
            self.assertFalse((output/"src/Component/bin").exists())
