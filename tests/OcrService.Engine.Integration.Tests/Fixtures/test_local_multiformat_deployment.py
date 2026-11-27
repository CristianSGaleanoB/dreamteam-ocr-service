"""Offline deployment guards; no daemon, network or application containers."""

import importlib.util
import io
import json
import os
import shutil
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

SERVICE = Path(__file__).resolve().parents[3]


def module(name):
    spec = importlib.util.spec_from_file_location(
        name, SERVICE / "docker/multiformat" / (name + ".py")
    )
    result = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(result)
    return result


class DeploymentGuards(unittest.TestCase):
    def configured_control(self):
        """Resolve the actual Compose overlays using synthetic, isolated inputs only."""
        temporary = tempfile.TemporaryDirectory(prefix="sd6-multiformat-config-")
        self.addCleanup(temporary.cleanup)
        workspace = Path(temporary.name)
        service = workspace / "ocr-service"
        paperless = workspace / "paperless-ngx"
        shutil.copytree(SERVICE / "docker/compose", service / "docker/compose")
        shutil.copytree(SERVICE / "contracts/catalog", service / "contracts/catalog")
        (service / "contracts/manifest.sha256").write_bytes(
            (SERVICE / "contracts/manifest.sha256").read_bytes()
        )
        shutil.copytree(SERVICE / "contracts/catalog", paperless / "contracts/ocr")
        for relative in [".env", "iam/.env"]:
            path = service / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("")
        (service / ".env").write_text(
            "Engine__DeadlineSeconds=120\nEngine__MaximumConcurrency=1\n"
            "Engine__MaximumTextBytes=2097152\nEngine__MaximumPdfBytes=20971520\n"
            "Engine__MaximumCapturedCharacters=2097152\n"
        )
        (paperless / "PaperlessAcl").mkdir()
        (paperless / ".env").write_text("")
        (paperless / "PaperlessAcl/.env").write_text("")
        migrator = workspace / "migrator.env"
        migrator.write_text("")
        inputs = workspace / "inputs"
        for relative in [
            "public/ca.pem",
            "public/trust-registry.json",
            "worker/broker-password",
            "worker/event-signing.pem",
            "acl/broker-password",
            "acl/event-signing.pem",
            "acl/server.crt",
            "acl/server.key",
            "django/db-password",
            "django/secret-key",
            "django-db/db-password",
            "postgres/admin-password",
        ]:
            path = inputs / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(
                "synthetic configuration fixture; never a runtime credential\n"
            )
        control = module("control")
        control.WORKSPACE = workspace
        control.SERVICE = service
        control.LOCAL = service / "docker/.local/multiformat"
        control.ENV = {
            "PATH": os.environ["PATH"],
            "SD6_LOCAL_INPUT_ROOT": str(inputs),
            "SD6_LOCAL_ARTIFACT_ROOT": str(workspace / "artifacts"),
            "SD6_MIGRATOR_ENV_FILE": str(migrator),
            "ConnectionStrings__OcrDb": "Host=ocr-db;SSL Mode=VerifyFull",
            "KEYCLOAK_DB_PASSWORD": "synthetic",
            "KEYCLOAK_ACL_CLIENT_SECRET": "synthetic",
            "KEYCLOAK_OPERATOR_CLIENT_SECRET": "synthetic",
            "KEYCLOAK_DJANGO_CLIENT_SECRET": "synthetic",
            "KEYCLOAK_TLS_CERT_FILE": str(inputs / "keycloak/server.crt"),
            "KEYCLOAK_TLS_KEY_FILE": str(inputs / "keycloak/server.key"),
        }
        return control

    def test_unknown_gateway_route_never_connects_upstream(self):
        gateway = module("gateway")
        handler = object.__new__(gateway.Relay)
        handler.command = "POST"
        handler.path = "/arbitrary-url"
        errors = []
        handler.send_error = errors.append
        with patch.object(gateway.http.client, "HTTPConnection") as connection:
            handler.forward()
            connection.assert_not_called()
        self.assertEqual([404], errors)

    def test_ambiguous_request_length_never_reads_or_forwards_body(self):
        gateway = module("gateway")
        handler = object.__new__(gateway.Relay)
        handler.command = "PUT"
        handler.path = "/tika/rmeta/text"
        errors = []

        class Headers:
            def get_all(self, *args):
                return ["1", "2"]

            def get(self, *args):
                return None

        handler.headers = Headers()
        handler.send_error = errors.append
        with patch.object(gateway.http.client, "HTTPConnection") as connection:
            handler.forward()
            connection.assert_not_called()
        self.assertEqual([413], errors)

    def test_namespace_mapping_distinguishes_unmapped_gateway_from_real_owner(self):
        control = module("control")
        self.assertFalse(control.identity_is_mapped("uid", 1654, "1000 0 1\n"))
        self.assertTrue(control.identity_is_mapped("uid", 1654, "0 0 4294967295\n"))
        self.assertTrue(control.identity_is_mapped("uid", 1654, "0 100000 65536\n"))
        self.assertFalse(control.identity_is_mapped("uid", 1654, "invalid"))

    def test_owner_read_denial_is_not_overridden_by_group_or_other_bits(self):
        control = module("control")
        metadata = SimpleNamespace(st_uid=1654, st_gid=1654, st_mode=0o044)
        self.assertFalse(control.mode_allows_read(metadata, 1654, 1654))
        metadata.st_uid = 999
        self.assertTrue(control.mode_allows_read(metadata, 1654, 1654))
        metadata.st_mode = 0o004
        self.assertFalse(control.mode_allows_read(metadata, 1654, 1654))

    def test_unmapped_tls_ownership_is_pending_instead_of_falsely_rejected(self):
        control = module("control")
        with tempfile.TemporaryDirectory() as directory:
            key = Path(directory) / "server.key"
            key.write_bytes(b"synthetic")
            key.chmod(0o600)
            service = {
                "user": "1654:1654",
                "volumes": [
                    {"target": "/run/converter-tls/server.key", "source": str(key)}
                ],
            }
            with patch.object(control, "identity_is_mapped", return_value=False):
                errors, pending = control.converter_tls_permissions(service)
            self.assertEqual([], errors)
            self.assertEqual(1, len(pending))
            self.assertIn("user namespace", pending[0])
            key.chmod(0o604)
            with patch.object(control, "identity_is_mapped", return_value=False):
                errors, _ = control.converter_tls_permissions(service)
            self.assertEqual(
                ["Converter private key must deny all access to other users"], errors
            )

    def test_gateway_must_keep_nonroot_identity(self):
        control = module("control")
        errors, _ = control.converter_tls_permissions({"user": "0:0"})
        self.assertEqual(
            ["Gateway must retain its configured non-root UID/GID 1654"], errors
        )

    def test_tls_probe_uses_existing_image_identity_and_never_starts_dependencies(self):
        control = module("control")
        with (
            patch.object(control, "daemon"),
            patch.object(
                control,
                "model",
                return_value={"services": {"ocr-converters": {"user": "1654:1654"}}},
            ),
            patch.object(
                control, "command", return_value=SimpleNamespace(returncode=0)
            ) as command,
            patch("sys.stdout", new=io.StringIO()),
        ):
            control.tls_check()
        args = command.call_args.args[0]
        self.assertIn("--no-deps", args)
        self.assertIn("--rm", args)
        self.assertEqual("never", args[args.index("--pull") + 1])
        self.assertNotIn("--user", args)
        self.assertNotIn("--privileged", args)
        self.assertIn("server.load_cert_chain", args[-1])
        self.assertIn("ssl.create_default_context", args[-1])

    def test_tls_probe_failure_suppresses_private_provider_output(self):
        control = module("control")
        with (
            patch.object(control, "daemon"),
            patch.object(
                control,
                "model",
                return_value={"services": {"ocr-converters": {"user": "1654:1654"}}},
            ),
            patch.object(
                control,
                "command",
                return_value=SimpleNamespace(
                    returncode=1, stderr="private provider detail"
                ),
            ),
        ):
            with self.assertRaisesRegex(
                RuntimeError, "Private output suppressed"
            ) as caught:
                control.tls_check()
            self.assertNotIn("private provider detail", str(caught.exception))

    def test_other_startup_blockers_cannot_be_cleared_by_tls_probe(self):
        control = module("control")
        report = {
            "configuration_errors": [],
            "startup_blockers": ["missing build pin", "TLS pending"],
        }
        with (
            patch.object(control, "daemon"),
            patch.object(control, "validate", return_value=report),
            patch.object(
                control, "model", return_value={"services": {"ocr-converters": {}}}
            ),
            patch.object(
                control, "converter_tls_permissions", return_value=([], ["TLS pending"])
            ),
            patch.object(control, "tls_check") as probe,
        ):
            with self.assertRaisesRegex(
                RuntimeError, "resolve all startup prerequisites"
            ):
                control.start()
            probe.assert_not_called()

    def test_unreadable_runtime_tls_blocks_all_dependency_startup(self):
        control = module("control")
        with tempfile.TemporaryDirectory() as directory:
            (Path(directory) / "build-state.json").write_text(
                json.dumps({"images": {}, "source_sha256": {}})
            )
            with (
                patch.object(control, "LOCAL", Path(directory)),
                patch.object(control, "daemon"),
                patch.object(
                    control,
                    "validate",
                    return_value={
                        "configuration_errors": [],
                        "startup_blockers": ["TLS pending"],
                    },
                ),
                patch.object(
                    control, "model", return_value={"services": {"ocr-converters": {}}}
                ),
                patch.object(
                    control,
                    "converter_tls_permissions",
                    return_value=([], ["TLS pending"]),
                ),
                patch.object(control, "image_ids", return_value={}),
                patch.object(control, "source_fingerprints", return_value={}),
                patch.object(
                    control, "tls_check", side_effect=RuntimeError("TLS unreadable")
                ),
                patch.object(control, "dependency_inventory") as dependencies,
            ):
                with self.assertRaisesRegex(RuntimeError, "TLS unreadable"):
                    control.start()
                dependencies.assert_not_called()

    def test_build_manifest_rejects_changed_base_identity(self):
        builder = module("build_manifest")
        with tempfile.TemporaryDirectory() as temporary:
            app = Path(temporary)
            (app / "deployment").mkdir()
            (app / "deployment/engine-manifest-image.compatibility-v4.json").write_text(
                "{}"
            )
            with self.assertRaisesRegex(ValueError, "base manifest changed"):
                builder.write_manifest(app)

    def test_manifest_measures_assemblies_and_runtime_paths(self):
        builder = module("build_manifest")
        with tempfile.TemporaryDirectory() as temporary:
            app = Path(temporary)
            (app / "deployment").mkdir()
            (app / "contracts").mkdir()
            (app / "Engines").mkdir()
            tool = app / "tool"
            tool.write_bytes(b"synthetic tool bytes")
            tool_digest = builder.digest(tool)
            base = {
                "tool_files": {"ocrmypdf": {"path": str(tool), "sha256": tool_digest}},
                "language_data_path": str(tool),
                "language_data_digest": tool_digest,
                "input_preparation": {
                    "script_path": str(tool),
                    "script_sha256": tool_digest,
                    "executable_path": str(tool),
                    "executable_sha256": tool_digest,
                },
            }
            baseline = app / "deployment/engine-manifest-image.compatibility-v4.json"
            baseline.write_text(json.dumps(base))
            (app / "deployment/auxiliaries.json").write_text("{}")
            for name in [
                "manifest.sha256",
                "engine-requirements.txt",
                "multiformat-requirements.txt",
            ]:
                (app / "contracts" / name).write_text("synthetic " + name)
            for name in [
                "OcrService.Infrastructure",
                "OcrService.Application",
                "PaperlessAcl.Contracts",
            ]:
                (app / (name + ".dll")).write_text("synthetic " + name)
            for name in ["prepare_multiformat.py", "process_multiformat.py"]:
                (app / "Engines" / name).write_text("pass\n")
            with patch.object(builder, "BASE_PIN", builder.digest(baseline)):
                manifest = builder.write_manifest(app)
            self.assertEqual(
                builder.digest(app / "OcrService.Infrastructure.dll"),
                manifest["assemblies"]["OcrService.Infrastructure"],
            )
            self.assertEqual(
                str(app / "Engines/prepare_multiformat.py"),
                manifest["scripts"]["preparation"]["path"],
            )
            self.assertEqual(
                "SD6_MULTIFORMAT_MANIFEST_SHA256="
                + builder.digest(app / "deployment/multiformat-manifest.json")
                + "\n",
                (app / "deployment/deployment-pins.env").read_text(),
            )

    def test_builder_rejects_runtime_drift(self):
        builder = module("build_manifest")
        with tempfile.TemporaryDirectory() as temporary:
            app = Path(temporary)
            (app / "deployment").mkdir()
            tool = app / "tool"
            tool.write_bytes(b"changed")
            base = {
                "tool_files": {"tool": {"path": str(tool), "sha256": "0" * 64}},
                "language_data_path": str(tool),
                "language_data_digest": "0" * 64,
                "input_preparation": {
                    "script_path": str(tool),
                    "script_sha256": "0" * 64,
                    "executable_path": str(tool),
                    "executable_sha256": "0" * 64,
                },
            }
            baseline = app / "deployment/engine-manifest-image.compatibility-v4.json"
            baseline.write_text(json.dumps(base))
            with (
                patch.object(builder, "BASE_PIN", builder.digest(baseline)),
                self.assertRaisesRegex(ValueError, "runtime does not match"),
            ):
                builder.write_manifest(app)

    def test_launcher_retains_project_and_existing_private_files(self):
        control = module("control")
        args = control.compose("config", "--quiet")
        self.assertEqual("sd6-ocr-local", args[args.index("-p") + 1])
        self.assertEqual(4, sum(str(p).endswith("/.env") for p in args))
        self.assertEqual(
            [str(control.WORKSPACE / path) for path in control.PRIVATE],
            [
                args[index + 1]
                for index, value in enumerate(args)
                if value == "--env-file"
            ][:4],
        )
        self.assertEqual(
            str(control.SERVICE / "docker/compose/compose.multiformat.yaml"), args[-3]
        )

    def test_synthetic_topology_has_no_configuration_errors_without_private_specs(self):
        control = self.configured_control()
        self.assertFalse((control.WORKSPACE / "paperless-ngx/specs").exists())
        result = control.validate()
        self.assertEqual([], result["configuration_errors"])
        self.assertTrue(
            result["startup_blockers"],
            "Synthetic inputs must never qualify runtime startup",
        )

    def test_resolved_topology_rejects_changed_contract_distribution(self):
        control = self.configured_control()
        (control.SERVICE / "contracts/manifest.sha256").write_text("tampered\n")
        result = control.validate()
        self.assertIn(
            "Contract distribution manifest differs from qualified source",
            result["configuration_errors"],
        )

    def test_resolved_topology_rejects_public_converter_port(self):
        control = self.configured_control()
        config = control.model()
        config["services"]["tika"]["ports"] = [
            {"target": 9998, "published": "19998", "host_ip": "127.0.0.1"}
        ]
        result = control.validate(config)
        self.assertIn(
            "Unexpected published internal endpoint: tika",
            result["configuration_errors"],
        )

    def test_resolved_topology_rejects_legacy_profile(self):
        control = self.configured_control()
        config = control.model()
        config["services"]["django"]["environment"]["PAPERLESS_OCR_SERVICE_PROFILE"] = (
            "general-pdf"
        )
        result = control.validate(config)
        self.assertIn(
            "Required Django setting mismatch: PAPERLESS_OCR_SERVICE_PROFILE",
            result["configuration_errors"],
        )

    def test_public_selector_does_not_require_ignored_historical_intake_flag(self):
        control = self.configured_control()
        config = control.model()
        config["services"]["django"]["environment"].pop(
            "PAPERLESS_OCR_I8_INTAKE_ENABLED", None
        )
        result = control.validate(config)
        self.assertNotIn(
            "Required Django setting mismatch: PAPERLESS_OCR_I8_INTAKE_ENABLED",
            result["configuration_errors"],
        )

    def test_resolved_topology_rejects_incorrect_acl_catalog_directory(self):
        control = self.configured_control()
        config = control.model()
        config["services"]["acl"]["environment"]["Acl__G5__Runtime__CatalogRoot"] = (
            "/app/canonical-contracts/catalog"
        )
        result = control.validate(config)
        self.assertIn(
            "ACL catalog path must match its existing Dockerfile COPY destination",
            result["configuration_errors"],
        )


if __name__ == "__main__":
    unittest.main()
