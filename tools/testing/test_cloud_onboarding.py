import importlib.util
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import json
import hashlib
import ipaddress
import sys
from types import SimpleNamespace

ROOT = Path(__file__).resolve().parents[2]


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class CloudOnboardingTests(unittest.TestCase):
    def test_existing_transport_key_grant_can_be_reused_but_group_access_is_refused(self):
        cloud = load("cloud_onboarding", ROOT/"scripts/dev/cloud_onboarding.py")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            key = root/"api-key"
            key.write_text("synthetic")
            key.chmod(0o640)
            settings = root/"settings.json"
            settings.write_text(json.dumps(dict(endpoint="https://synthetic.example.test/", resource_alias="synthetic",
                key_file=str(key), pricing_tier="F0")))
            writes = {}
            acl = b'user::rw-\nuser:1654:r--\ngroup::---\nmask::r--\nother::---\n'
            dev = SimpleNamespace(STATE=root, REPO=ROOT, check=lambda: None, run=lambda args: acl,
                grant=lambda *args: self.fail("Existing key grant must not be rewritten"),
                env_file=lambda name, values: writes.update({name: values}))
            cloud.configure(dev, settings)
            self.assertIn("azure.env", writes)
            dev.run = lambda args: acl.replace(b'group::---', b'group::r--')
            with self.assertRaisesRegex(RuntimeError, "unapproved"):
                cloud.configure(dev, settings)

    def test_setup_cloud_prompts_once_and_reuses_existing_private_configuration(self):
        cloud = load("cloud_onboarding", ROOT/"scripts/dev/cloud_onboarding.py")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            state = root/"cloud-state"
            settings = root/"config"
            def write(name, content):
                path = state/name
                path.parent.mkdir(parents=True, exist_ok=True)
                cloud.private_write(path, content)
            def env_file(name, values):
                write(name, "".join(f"{k}='{v}'\n" for k, v in values.items()))
            dev = SimpleNamespace(STATE=state, REPO=ROOT, PROJECT="synthetic-cloud", identity="fixture",
                state_root=root, CLOUD_CONFIG=settings, CLOUD_SELECTION=settings/"selection.json",
                setup=lambda: state.mkdir(exist_ok=True), check=lambda: None, grant=lambda *args: None,
                write=write, env_file=env_file)
            with patch("builtins.input", side_effect=["https://synthetic.example.test/", ""]), \
                    patch.object(cloud.getpass, "getpass", return_value="synthetic-private-key") as prompt, \
                    patch.object(cloud, "ensure_networks"):
                cloud.setup_cloud(dev)
                prompt.assert_called_once()
            before = {p: p.read_bytes() for p in root.rglob("*") if p.is_file()}
            with patch("builtins.input", side_effect=AssertionError("No repeated prompt")), \
                    patch.object(cloud.getpass, "getpass", side_effect=AssertionError("No repeated key prompt")), \
                    patch.object(cloud, "ensure_networks"):
                cloud.setup_cloud(dev)
            self.assertEqual(before, {p: p.read_bytes() for p in root.rglob("*") if p.is_file()})
            self.assertNotIn("synthetic-private-key", (state/"azure.env").read_text())
            self.assertEqual((settings/"api-key").stat().st_mode & 0o777, 0o600)

    def test_runtime_validation_refuses_missing_cloud_tables(self):
        cloud = load("cloud_onboarding", ROOT/"scripts/dev/cloud_onboarding.py")
        dev = SimpleNamespace(compose=lambda *args: list(args), docker=lambda *args: b"6\n" if "psql" in args else b"")
        with self.assertRaisesRegex(RuntimeError, "migrations are incomplete"):
            cloud.validate_runtime(dev)

    def test_cloud_selection_is_separate_and_local_default_is_preserved(self):
        with tempfile.TemporaryDirectory() as directory:
            environment = {"XDG_CONFIG_HOME": directory + "/config", "XDG_STATE_HOME": directory + "/state"}
            with patch.dict(os.environ, environment), patch.object(sys, "argv", ["dev.py"]):
                local = load("local_selection", ROOT/"scripts/dev/dev.py")
            with patch.dict(os.environ, environment), patch.object(sys, "argv", ["dev.py", "--cloud"]):
                cloud = load("cloud_selection", ROOT/"scripts/dev/dev.py")
            self.assertEqual(local.PROJECT, "sd6-ocr-dev")
            self.assertNotEqual(local.PROJECT, cloud.PROJECT)
            self.assertNotEqual(local.STATE, cloud.STATE)

    def test_private_creation_is_exclusive_and_owner_only(self):
        cloud = load("cloud_onboarding", ROOT/"scripts/dev/cloud_onboarding.py")
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)/"private"
            cloud.private_write(path, "synthetic")
            self.assertEqual(path.stat().st_mode & 0o777, 0o600)
            with self.assertRaises(FileExistsError):
                cloud.private_write(path, "replacement")
            self.assertEqual(path.read_text(), "synthetic")

    def test_subnet_selection_handles_null_ipam_and_avoids_occupied_ranges(self):
        cloud = load("cloud_onboarding", ROOT/"scripts/dev/cloud_onboarding.py")
        with tempfile.TemporaryDirectory() as directory:
            def docker(*args):
                return b'network-id' if 'ls' in args else json.dumps([
                    {"IPAM": {"Config": None}},
                    {"IPAM": {"Config": [{"Subnet": "10.240.0.0/24"}]}}]).encode()
            root = Path(directory)
            dev = SimpleNamespace(STATE=root, docker=docker,
                write=lambda name, content: (root/name).write_text(content))
            cloud.ensure_networks(dev, ["iam", "g5"])
            networks = json.loads((root/"cloud-networks.json").read_text())["networks"]
            subnets = [ipaddress.ip_network(value["ipam"]["config"][0]["subnet"]) for value in networks.values()]
            self.assertFalse(subnets[0].overlaps(subnets[1]))
            for subnet in subnets:
                self.assertFalse(subnet.overlaps(ipaddress.ip_network("10.240.0.0/24")))

    def test_build_creates_directory_before_compose_validation(self):
        with tempfile.TemporaryDirectory() as directory:
            with patch.dict(os.environ, {"SD6_OCR_DEV_STATE": directory}):
                dev = load("build_order", ROOT/"scripts/dev/dev.py")
            def model():
                self.assertTrue((Path(directory)/"build").is_dir())
                raise RuntimeError("validation boundary")
            with patch.object(dev, "check"), patch.object(dev, "model", side_effect=model), \
                    patch.object(sys, "argv", ["dev.py", "build"]):
                with self.assertRaisesRegex(RuntimeError, "validation boundary"):
                    dev.main()

    def test_startup_checks_the_configured_iam_port(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root/"build").mkdir()
            (root/"build/cloud-pins.env").touch()
            with patch.dict(os.environ, {"SD6_OCR_DEV_STATE": directory}):
                dev = load("configured_port", ROOT/"scripts/dev/dev.py")
            config = {"services": {"keycloak": {"ports": [{"host_ip": "127.0.0.1", "published": "29443"}]}}}
            with patch.object(dev, "model", return_value=config), patch.object(dev, "claim"), \
                    patch.object(dev, "measured_pin"), patch.object(dev, "docker", return_value=b""), \
                    patch.object(dev.socket, "socket") as sockets, patch.object(sys, "argv", ["dev.py", "up"]):
                dev.main()
                sockets.return_value.__enter__.return_value.bind.assert_called_once_with(("127.0.0.1", 29443))

    def test_measured_policy_cannot_be_bound_to_another_image(self):
        cloud = load("cloud_onboarding", ROOT/"scripts/dev/cloud_onboarding.py")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root/"build").mkdir()
            manifest = b'synthetic-measured-policy'
            (root/"build/cloud-manifest.json").write_bytes(manifest)
            dev = SimpleNamespace(STATE=root, example=lambda _: {"SD6_CLOUD_IMAGE": "sha256:" + "a"*64})
            config = {"services": {"ocr-service": {"image": "sha256:" + "b"*64, "environment": {
                "Ocr__PolicyManifestSha256": hashlib.sha256(manifest).hexdigest()}}}}
            with self.assertRaisesRegex(RuntimeError, "immutable image"):
                cloud.measured_pin(dev, config)

    def test_cloud_overlay_is_explicit_and_retains_existing_compose_inputs(self):
        with tempfile.TemporaryDirectory() as directory:
            with patch.dict(os.environ, {"SD6_OCR_DEV_STATE": directory}):
                dev = load("cloud_dev", ROOT/"scripts/dev/dev.py")
            local = dev.compose("config")
            self.assertNotIn(str(ROOT/"docker/compose/compose.azure-ocr.yaml"), local)
            (Path(directory)/"azure.env").write_text("synthetic-settings")
            cloud = dev.compose("config")
            self.assertIn(str(ROOT/"docker/compose/compose.azure-ocr.yaml"), cloud)
            for name in dev.FILES:
                self.assertIn(str(ROOT/"docker/compose"/name), cloud)
            self.assertEqual(cloud[-1], "config")

    def test_configuration_writes_only_nonsecret_settings_and_starts_paused(self):
        cloud = load("cloud_onboarding", ROOT/"scripts/dev/cloud_onboarding.py")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            key = root/"private-key"
            key.write_text("synthetic-do-not-copy-key")
            key.chmod(0o600)
            settings = root/"settings.json"
            settings.write_text(json.dumps(dict(endpoint="https://synthetic.example.test/", resource_alias="synthetic",
                key_file=str(key), pricing_tier="F0")))
            writes = {}
            class Dev:
                STATE = root
                REPO = ROOT
                def check(self):
                    pass
                def grant(self, *args):
                    pass
                def env_file(self, name, values):
                    writes[name] = values
            cloud.configure(Dev(), settings)
            values = writes["azure.env"]
            self.assertEqual(values["CloudExecution__SubmissionPaused"], "true")
            self.assertEqual(values["SD6_AZURE_KEY_FILE"], key)
            self.assertNotIn(key.read_text(), json.dumps(values, default=str))
            self.assertEqual(key.read_text(), "synthetic-do-not-copy-key")

    def test_existing_cloud_configuration_is_preserved_without_grant_changes(self):
        cloud = load("cloud_onboarding", ROOT/"scripts/dev/cloud_onboarding.py")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            key = root/"private-key"
            key.write_text("synthetic")
            key.chmod(0o600)
            settings = root/"settings.json"
            settings.write_text(json.dumps(dict(endpoint="https://synthetic.example.test/", resource_alias="synthetic", key_file=str(key), pricing_tier="F0")))
            (root/"azure.env").write_text("retained")
            class Dev:
                STATE = root
                REPO = ROOT
                def check(self):
                    pass
                def grant(self, *args):
                    raise AssertionError("Existing state must not be regranted")
            with self.assertRaisesRegex(RuntimeError, "Existing Azure configuration retained"):
                cloud.configure(Dev(), settings)
            self.assertEqual((root/"azure.env").read_text(), "retained")


if __name__ == "__main__":
    unittest.main()
