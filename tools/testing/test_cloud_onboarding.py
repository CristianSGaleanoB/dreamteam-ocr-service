import hashlib
import importlib.util
import json
import os
import shutil
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts/docker"))


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


class CloudOnboardingTests(unittest.TestCase):
    def test_runtime_validation_refuses_missing_cloud_tables(self):
        cloud = load("cloud_onboarding", ROOT / "scripts/docker/cloud_onboarding.py")
        dev = SimpleNamespace(
            compose=lambda *args: list(args),
            docker=lambda *args: b"6\n" if "psql" in args else b"",
        )
        with self.assertRaisesRegex(RuntimeError, "migrations are incomplete"):
            cloud.validate_runtime(dev)

    def test_cloud_selection_shares_project_and_state_with_local(self):
        """Provider selection shares one project and private state."""
        with tempfile.TemporaryDirectory() as directory:
            environment = {
                "XDG_CONFIG_HOME": directory + "/config",
                "XDG_STATE_HOME": directory + "/state",
            }
            with (
                patch.dict(os.environ, environment),
                patch.object(sys, "argv", ["deployment.py"]),
            ):
                local = load("local_selection", ROOT / "scripts/docker/deployment.py")
            with (
                patch.dict(os.environ, environment),
                patch.object(sys, "argv", ["deployment.py", "--cloud"]),
            ):
                cloud = load("cloud_selection", ROOT / "scripts/docker/deployment.py")
            self.assertEqual(local.PROJECT, "ocr")
            self.assertEqual(cloud.PROJECT, "ocr")
            self.assertEqual(local.STATE, cloud.STATE)
            self.assertFalse((local.STATE / "azure.env").is_file())

    def test_build_creates_directory_before_compose_validation(self):
        with tempfile.TemporaryDirectory() as directory:
            with patch.dict(os.environ, {"SD6_OCR_DEV_STATE": directory}):
                dev = load("build_order", ROOT / "scripts/docker/deployment.py")

            def model(**kwargs):
                self.assertTrue((Path(directory) / "build").is_dir())
                raise RuntimeError("validation boundary")

            with (
                patch.object(dev, "check"),
                patch.object(dev, "model", side_effect=model),
                patch.object(sys, "argv", ["deployment.py", "build"]),
                self.assertRaisesRegex(RuntimeError, "validation boundary"),
            ):
                dev.main()

    def test_startup_checks_the_configured_iam_port(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "build").mkdir()
            (root / "build/cloud-pins.env").touch()
            with patch.dict(os.environ, {"SD6_OCR_DEV_STATE": directory}):
                dev = load("configured_port", ROOT / "scripts/docker/deployment.py")
            config = {
                "services": {
                    "keycloak": {
                        "ports": [{"host_ip": "127.0.0.1", "published": "29443"}],
                    },
                },
            }
            with (
                patch.object(dev, "model", return_value=config),
                patch.object(dev, "check"),
                patch.object(dev, "ensure_administration_inputs"),
                patch("network_configuration.ensure"),
                patch.object(dev, "claim"),
                patch.object(dev, "measured_pin"),
                patch("iam_configuration.verify"),
                patch.object(dev, "docker", return_value=b""),
                patch.object(dev.socket, "socket") as sockets,
                patch.object(sys, "argv", ["deployment.py", "up"]),
            ):
                dev.main()
                sockets.return_value.__enter__.return_value.bind.assert_called_once_with(
                    ("127.0.0.1", 29443),
                )


class CloudPreparationFixture:
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="sd6-cloud-preparation-")
        self.addCleanup(self.temp.cleanup)
        self.state = Path(self.temp.name)
        self.dev = load("offline_dev", ROOT / "scripts/docker/deployment.py")
        self.dev.STATE = self.state
        self.cloud = load("offline_cloud", ROOT / "scripts/docker/cloud_onboarding.py")
        self.image = "sha256:" + "a" * 64
        self.manifest = json.dumps(
            {
                "revision": 1,
                "provider": "azure-document-intelligence",
                "api_version": "2024-11-30",
                "model_id": "prebuilt-read",
                "resource_alias": "synthetic",
                "endpoint": "https://synthetic.example.test/",
                "configuration_digest": "b" * 64,
                "catalog_digest": "c" * 64,
                "assemblies": {"Synthetic": "d" * 64},
                "files": {"/app/synthetic": "e" * 64},
            },
        ).encode()
        self.dev.env_file(
            "azure.env",
            {
                "AzureDocumentIntelligence__Endpoint": "https://synthetic.example.test/",
                "AzureDocumentIntelligence__ResourceAlias": "synthetic",
                "AzureDocumentIntelligence__AllowedEndpointHosts__0": "synthetic.example.test",
                "AzureDocumentIntelligence__SubmissionTimeoutSeconds": "15",
                "DocumentProcessing__MaximumInputBytes": "20971520",
                "CloudExecution__SubmissionPaused": "true",
                "Unexpected__Secret": "must-never-leave-host",
                "SD6_AZURE_KEY_FILE": "/private/must-not-be-mounted",
                "Database__Password": "must-never-leave-host",
            },
        )
        self.commands = []
        self.check = patch.object(self.dev, "check").start()
        self.addCleanup(patch.stopall)
        patch.object(self.dev, "docker", side_effect=self.docker).start()

    def docker(self, *args, **kwargs):
        self.commands.append(args)
        if args[1:3] == ("image", "inspect"):
            return self.image.encode()
        if args[1] == "run":
            volume = args[args.index("--volume") + 1].split(":/cloud-output:")[0]
            target = (
                Path(volume)
                / Path(args[args.index("--cloud-manifest-output") + 1]).name
            )
            target.write_bytes(self.manifest)
        return b""

    def prepare(self):
        with self.cloud.preparation_lock(self.dev):
            if (self.state / "build/cloud-current.env").exists():
                self.cloud.accepted_policy(self.dev)
                return
            self.cloud.accepted_policy(self.dev, required=False)
            digest = hashlib.sha256(self.manifest).hexdigest()
            bundle = (
                self.state
                / "build/cloud-policies"
                / (digest + "-" + self.image.removeprefix("sha256:"))
            )
            bundle.mkdir(parents=True, mode=0o700)
            bundle.parent.chmod(0o700)
            for name, content in {
                "cloud-manifest.json": self.manifest,
                "cloud-pins.env": f"SD6_CLOUD_MANIFEST_SHA256='{digest}'\n",
                "cloud-image.env": f"SD6_CLOUD_IMAGE='{self.image}'\n",
            }.items():
                self.cloud.atomic_write(bundle / name, content)
            self.dev.grant(bundle / "cloud-manifest.json", 1654, "r")
            self.cloud.atomic_write(
                self.state / "build/cloud-current.env",
                f"SD6_CLOUD_POLICY_DIR='{bundle}'\nSD6_CLOUD_MANIFEST_SHA256='{digest}'\nSD6_CLOUD_IMAGE='{self.image}'\n",
            )


class OfflinePreparationTests(CloudPreparationFixture, unittest.TestCase):
    @unittest.skipUnless(
        (ROOT.parent / "paperless-ngx/scripts/docker/ocr_configuration.py").is_file(),
        "Optional sibling Paperless source unavailable",
    )
    def test_local_capability_exports_the_same_current_policy_to_django_and_acl(self):
        self.prepare()
        self.dev.write("ready.json", json.dumps({"repository": str(ROOT)}))
        workspace = ROOT.parent
        paper = workspace / "paperless-ngx"
        binding_module = load(
            "test_paperless_binding", paper / "scripts/docker/ocr_configuration.py"
        )
        manifest = self.state / "build/multiformat-manifest.json"
        manifest.write_text("synthetic local manifest")
        local_pin = hashlib.sha256(manifest.read_bytes()).hexdigest()
        self.dev.write(
            "build/deployment-pins.env",
            f"SD6_MULTIFORMAT_MANIFEST_SHA256='{local_pin}'\n",
        )
        self.dev.write(
            "provider.json",
            json.dumps({"version": 1, "provider": "local", "azure_recovery": True}),
        )
        binding = binding_module.read_binding(paper, self.state)
        expected = hashlib.sha256(self.manifest).hexdigest()
        self.assertEqual(binding["provider"], "local")
        self.assertEqual(binding["local_pin"], local_pin)
        self.assertEqual(binding["cloud_pin"], expected)
        integration = load(
            "test_policy_integration", paper / "scripts/docker/integrate.py"
        )
        destination = self.state / "paperless"
        (destination / "connector").mkdir(parents=True)
        (destination / "connector/oauth-secret").write_text("synthetic-test-credential")
        integration.dev.STATE = destination
        integration.write_config(
            self.state,
            "local",
            local_pin,
            {"registry_sha256": "f" * 64},
            False,
            binding,
        )
        django = self.dev.example(destination / "connector.env")
        acl = self.dev.example(destination / "acl.env")
        self.assertEqual(django["PAPERLESS_OCR_SERVICE_CLOUD_POLICY_DIGEST"], expected)
        self.assertIn(
            expected,
            [
                v
                for k, v in acl.items()
                if k.startswith("Acl__G5__Runtime__CloudPolicyDigests__")
            ],
        )
        self.assertEqual(
            json.loads((destination / "integration.json").read_text())["local_pin"],
            local_pin,
        )
        self.assertNotIn(
            "synthetic.example.test", (destination / "connector.env").read_text()
        )
        manifest.write_text("rebuilt synthetic local manifest")
        changed = hashlib.sha256(manifest.read_bytes()).hexdigest()
        self.cloud.atomic_write(
            self.state / "build/deployment-pins.env",
            f"SD6_MULTIFORMAT_MANIFEST_SHA256='{changed}'\n",
        )
        refreshed = binding_module.read_binding(paper, self.state)
        self.assertNotEqual(binding["local_pin"], refreshed["local_pin"])
        self.assertEqual(refreshed["cloud_pin"], expected)

    def test_repeated_preparation_preserves_complete_accepted_binding(self):
        self.prepare()
        accepted = self.cloud.accepted_policy(self.dev)
        before = {p.name: p.read_bytes() for p in accepted.iterdir() if p.is_file()}
        self.prepare()
        self.assertEqual(
            before,
            {p.name: p.read_bytes() for p in accepted.iterdir() if p.is_file()},
        )
        self.assertFalse(list((self.state / "build").glob(".cloud-candidate-*")))

    def test_runtime_resolves_tag_to_immutable_image(self):
        self.prepare()
        config = {
            "services": {
                "ocr-service": {
                    "image": self.cloud.SHARED_IMAGE_TAG,
                    "environment": {
                        "Ocr__PolicyManifestSha256": hashlib.sha256(
                            self.manifest,
                        ).hexdigest(),
                    },
                },
            },
        }
        self.cloud.measured_pin(self.dev, config)
        self.image = "sha256:" + "f" * 64
        with self.assertRaisesRegex(RuntimeError, "immutable image|image.*binding"):
            self.cloud.measured_pin(self.dev, config)

    def test_partial_legacy_artifacts_fail_closed_before_measurement(self):
        self.dev.write("build/cloud-manifest.json", self.manifest)
        with self.assertRaisesRegex(RuntimeError, "partial|incomplete"):
            self.prepare()
        self.assertFalse(any(c[1] == "run" for c in self.commands))

    def test_group_access_and_symlinked_build_directory_are_rejected(self):
        build = self.state / "build"
        build.mkdir(mode=0o750)
        with self.assertRaisesRegex(RuntimeError, "permissions|access"):
            self.prepare()
        build.rmdir()
        other = self.state / "other"
        other.mkdir(mode=0o700)
        build.symlink_to(other)
        with self.assertRaisesRegex(RuntimeError, "symlink|type"):
            self.prepare()

    def test_corrupted_retained_digest_preserves_manifest_and_pointer(self):
        self.prepare()
        policy = self.cloud.accepted_policy(self.dev)
        original = (policy / "cloud-manifest.json").read_bytes()
        pointer = (self.state / "build/cloud-current.env").read_bytes()
        self.cloud.atomic_write(
            policy / "cloud-pins.env",
            "SD6_CLOUD_MANIFEST_SHA256='" + "f" * 64 + "'\n",
        )
        with self.assertRaisesRegex(RuntimeError, "digest/image binding"):
            self.prepare()
        self.assertEqual((policy / "cloud-manifest.json").read_bytes(), original)
        self.assertEqual((self.state / "build/cloud-current.env").read_bytes(), pointer)

    def test_transport_acl_mask_is_permitted_but_other_named_users_are_refused(self):
        build = self.state / "build"
        build.mkdir(mode=0o700)
        self.dev.grant(build, 1654, "rwx")
        self.prepare()
        self.dev.grant(build, 42, "r")
        with self.assertRaisesRegex(RuntimeError, "unauthorized"):
            self.prepare()

    def test_resolved_compose_keeps_shared_topology_and_separates_selection_from_recovery(
        self,
    ):
        self.prepare()
        policy = self.cloud.accepted_policy(self.dev)
        with patch.object(self.dev, "STATE", self.state / "onboarding"):
            self.dev.setup()
            source = self.dev.STATE
        self.dev.STATE = source
        self.dev.env_file(
            "azure.env",
            {
                "SD6_AZURE_KEY_FILE": str(self.state / "synthetic-key"),
                "AzureDocumentIntelligence__Endpoint": "https://synthetic.example.test/",
                "CloudExecution__SubmissionPaused": "true",
            },
        )
        self.cloud.atomic_write(self.state / "synthetic-key", "synthetic-only")
        destination = source / "build/cloud-policies" / policy.name
        destination.parent.mkdir(parents=True, mode=0o700)
        shutil.copytree(policy, destination)
        self.dev.write(
            "build/cloud-current.env",
            (self.state / "build/cloud-current.env")
            .read_text()
            .replace(str(policy), str(destination)),
        )
        real_docker = load("resolved_dev", ROOT / "scripts/docker/deployment.py")
        real_docker.STATE = source
        with patch.object(self.dev, "docker", wraps=real_docker.docker):
            local = json.loads(
                self.dev.docker(
                    *self.dev.compose_without_azure(
                        "--profile",
                        "migration",
                        "config",
                        "--format",
                        "json",
                    ),
                ),
            )
            self.dev.write(
                "provider.json",
                json.dumps(
                    {
                        "version": 1,
                        "provider": "azure-document-intelligence",
                        "azure_recovery": True,
                    },
                ),
            )
            azure = json.loads(
                self.dev.docker(
                    *self.dev.compose(
                        "--profile",
                        "migration",
                        "config",
                        "--format",
                        "json",
                    ),
                ),
            )
            self.assertEqual(set(local["services"]), set(azure["services"]))
            for name in [
                "ocr-db",
                "g5-broker",
                "keycloak",
                "postgres",
                "ocr-migrate",
                "ocr-converters",
            ]:
                self.assertEqual(local["services"][name], azure["services"][name])
            environment = azure["services"]["ocr-service"]["environment"]
            self.assertEqual(
                environment["AzureDocumentIntelligence__Endpoint"],
                "https://synthetic.example.test/",
            )
            self.assertEqual(environment["CloudExecution__SubmissionPaused"], "true")
            self.assertEqual(
                environment["Ocr__PolicyManifestSha256"],
                hashlib.sha256(self.manifest).hexdigest(),
            )
            self.assertEqual(
                environment["Ocr__Provider"],
                "local",
            )
            self.assertEqual(
                local["services"]["ocr-service"]["image"],
                azure["services"]["ocr-service"]["image"],
            )
            self.assertNotIn(
                "AzureDocumentIntelligence__Endpoint",
                local["services"]["ocr-service"]["environment"],
            )
            self.cloud.atomic_write(
                source / "provider.json",
                json.dumps({"version": 1, "provider": "local", "azure_recovery": True}),
            )
            recovered = json.loads(
                self.dev.docker(
                    *self.dev.compose(
                        "--profile",
                        "migration",
                        "config",
                        "--format",
                        "json",
                    ),
                ),
            )
            self.assertEqual(
                recovered["services"]["ocr-service"]["environment"]["Ocr__Provider"],
                "local",
            )
            self.assertEqual(
                recovered["services"]["ocr-service"]["environment"][
                    "Ocr__CloudEnabled"
                ],
                "false",
            )

    def test_azure_compose_loads_measured_interpolation_after_base_inputs(self):
        self.prepare()
        self.dev.write(
            "provider.json",
            json.dumps({"version": 1, "provider": "azure-document-intelligence"}),
        )
        command = self.dev.compose("config")
        env_files = [
            command[i + 1] for i, value in enumerate(command) if value == "--env-file"
        ]
        self.assertIn(str(self.state / "build/cloud-current.env"), env_files)
        self.assertEqual(
            command[-2],
            str(ROOT / "docker/compose/compose.cloud.yaml"),
        )
        self.assertNotIn(
            str(self.state / "azure.env"),
            self.dev.compose_without_azure("config"),
        )


if __name__ == "__main__":
    unittest.main()
