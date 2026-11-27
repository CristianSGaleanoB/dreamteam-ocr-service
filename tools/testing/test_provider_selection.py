import hashlib
import json
import os
import shutil
import subprocess
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import patch

import provider_selection
from test_cloud_onboarding import CloudPreparationFixture


class SelectionFixture(CloudPreparationFixture):
    def setUp(self):
        super().setUp()
        self.prepare()
        self.model = {
            "services": {
                "ocr-service": {
                    "image": self.cloud.SHARED_IMAGE_TAG,
                    "environment": {
                        "Ocr__PolicyManifestSha256": self.dev.example(
                            self.state / "build/cloud-current.env",
                        )["SD6_CLOUD_MANIFEST_SHA256"],
                    },
                },
            },
        }
        patch.object(self.dev, "claim").start()
        patch.object(self.dev, "model", return_value=self.model).start()
        patch.object(self.dev, "measured_pin").start()
        patch.object(
            provider_selection,
            "paperless_integration",
            return_value=None,
        ).start()
        self.commands.clear()


class ProviderSelectionTests(SelectionFixture, unittest.TestCase):
    def test_selection_is_atomic_persistent_and_does_not_authorize_submissions(self):
        before = (self.state / "azure.env").read_bytes()
        provider_selection.select_provider(self.dev, "azure-document-intelligence")
        self.assertEqual(self.dev.selected_provider(), "azure-document-intelligence")
        self.assertTrue(self.dev.cloud_recovery_enabled())
        self.assertEqual((self.state / "azure.env").read_bytes(), before)
        self.assertEqual((self.state / "provider.json").stat().st_mode & 0o777, 0o600)
        self.assertFalse((self.state / "provider-transition.json").exists())
        self.assertFalse(
            any("up" in command or "stop" in command for command in self.commands),
        )

    def test_selecting_local_keeps_azure_recovery_available(self):
        provider_selection.select_provider(self.dev, "azure-document-intelligence")
        provider_selection.select_provider(self.dev, "local")
        self.assertEqual(self.dev.selected_provider(), "local")
        self.assertTrue(self.dev.cloud_recovery_enabled())
        self.assertIn(
            str(self.dev.REPO / "docker/compose/compose.cloud.yaml"),
            self.dev.compose("config"),
        )

    def test_unpaused_azure_configuration_cannot_be_selected(self):
        path = self.state / "azure.env"
        path.write_text(
            path.read_text().replace(
                "SubmissionPaused='true'",
                "SubmissionPaused='false'",
            ),
        )
        with self.assertRaisesRegex(RuntimeError, "Pause"):
            provider_selection.select_provider(self.dev, "azure-document-intelligence")
        self.assertEqual(self.dev.selected_provider(), "local")
        self.assertFalse((self.state / "provider-transition.json").exists())

    def test_image_mismatch_preserves_selection_and_running_services(self):
        self.image = "sha256:" + "f" * 64
        with self.assertRaisesRegex(RuntimeError, "image"):
            provider_selection.select_provider(self.dev, "azure-document-intelligence")
        self.assertFalse((self.state / "provider.json").exists())
        self.assertFalse(any("stop" in command for command in self.commands))

    def test_failed_recreation_leaves_a_diagnosable_retryable_transition(self):
        def docker(*args, **kwargs):
            if "up" in args:
                raise RuntimeError("synthetic recreation failure")
            return self.docker(*args, **kwargs)

        with (
            patch.object(
                provider_selection,
                "running",
                side_effect=lambda dev, name: "worker" if name == "ocr-service" else "",
            ),
            patch.object(self.dev, "docker", side_effect=docker),
            self.assertRaisesRegex(RuntimeError, "transition incomplete"),
        ):
            provider_selection.select_provider(self.dev, "azure-document-intelligence")
        journal = json.loads((self.state / "provider-transition.json").read_text())
        self.assertTrue(journal["worker_running"])
        self.assertEqual(self.dev.selected_provider(), "azure-document-intelligence")
        provider_selection.select_provider(self.dev, "azure-document-intelligence")
        self.assertFalse((self.state / "provider-transition.json").exists())
        self.assertTrue(any("--force-recreate" in command for command in self.commands))

    def test_invalid_selection_files_fail_closed(self):
        path = self.state / "provider.json"
        cases = [
            "{}",
            "[]",
            "invalid",
            '{"version":true,"provider":"local"}',
            '{"version":1,"provider":"unknown"}',
            '{"version":1,"provider":"local","azure_recovery":"true"}',
        ]
        for content in cases:
            with self.subTest(content=content):
                self.cloud.atomic_write(path, content)
                with self.assertRaises(RuntimeError):
                    self.dev.selected_provider()
        path.unlink()
        path.symlink_to(self.state / "azure.env")
        with self.assertRaisesRegex(RuntimeError, "symlink"):
            self.dev.selected_provider()

    def test_refresh_refuses_recoverable_or_ambiguous_records(self):
        with (
            patch.object(provider_selection, "running", return_value=""),
            patch.object(provider_selection, "scalar", return_value=1),
            patch.object(provider_selection, "verify_empty_request_stream") as broker,
        ):
            with (
                patch.object(
                    provider_selection,
                    "running",
                    side_effect=lambda dev, service: (
                        "database" if service == "ocr-db" else ""
                    ),
                ),
                self.assertRaisesRegex(RuntimeError, "Recoverable or uncertain"),
            ):
                provider_selection.verify_policy_refresh(self.dev)
            broker.assert_not_called()

    def test_stopping_applications_also_stops_acl_when_webserver_is_already_stopped(
        self,
    ):
        from types import SimpleNamespace
        from unittest.mock import Mock

        paper = SimpleNamespace(
            compose=lambda *args: list(args), docker=Mock(return_value=b"")
        )
        with patch.object(
            provider_selection, "paperless_integration", return_value=paper
        ):
            provider_selection.stop_applications(self.dev)
        self.assertTrue(
            any(
                c.args == ("stop", "acl", "webserver")
                for c in paper.docker.call_args_list
            )
        )

    def test_probe_upgrade_is_targeted_and_refuses_running_applications(self):
        with patch.object(
            provider_selection,
            "running",
            side_effect=lambda dev, service: "broker" if service == "g5-broker" else "",
        ):
            provider_selection.prepare_policy_probe(self.dev)
        commands = [c for c in self.commands if "--force-recreate" in c]
        self.assertEqual(len(commands), 1)
        self.assertEqual(commands[0][-1], "g5-broker")
        self.assertIn("--no-deps", commands[0])
        self.assertNotIn("--volumes", commands[0])
        self.commands.clear()
        with (
            patch.object(provider_selection, "running", return_value="running"),
            self.assertRaisesRegex(RuntimeError, "stopped"),
        ):
            provider_selection.prepare_policy_probe(self.dev)
        self.assertFalse(any("--force-recreate" in c for c in self.commands))

    def test_existing_environment_with_completed_history_cannot_ignore_a_missing_group(
        self,
    ):
        self.dev.write("docker-owned", "synthetic ownership")
        with (
            patch.object(
                provider_selection,
                "running",
                side_effect=lambda dev, service: (
                    "database" if service == "ocr-db" else ""
                ),
            ),
            patch.object(provider_selection, "scalar", return_value=0),
            patch.object(provider_selection, "verify_empty_request_stream") as broker,
        ):
            provider_selection.verify_policy_refresh(self.dev)
        broker.assert_called_once_with(self.dev, allow_missing=False)

    def test_missing_database_cannot_authorize_refresh(self):
        with (
            patch.object(provider_selection, "running", return_value=""),
            self.assertRaisesRegex(RuntimeError, "database must be available"),
        ):
            provider_selection.verify_policy_refresh(self.dev)


class BrokerVerificationTests(unittest.TestCase):
    def command(self, *, exists=1, length=0, groups=None):
        calls = []
        if groups is None:
            groups = [["name", "worker", "pending", 0, "lag", 0]]

        def execute(*args):
            calls.append(args)
            return {"EXISTS": exists, "XLEN": length, "XINFO": groups}[args[0]]

        return execute, calls

    def test_empty_and_acknowledged_history_require_no_delivery_operations(self):
        for length in [0, 13]:
            execute, calls = self.command(length=length)
            provider_selection.verify_request_group(execute, "requests", "worker")
            self.assertEqual([c[0] for c in calls], ["EXISTS", "XLEN", "XINFO"])

    def test_pending_unread_unknown_and_malformed_group_state_fail_closed(self):
        for fields in [
            ["pending", 1, "lag", 0],
            ["pending", 0, "lag", 1],
            ["pending", 0, "lag", None],
            ["pending", 0],
            ["pending", False, "lag", 0],
        ]:
            with self.subTest(fields=fields):
                execute, calls = self.command(
                    length=1, groups=[["name", "worker", *fields]]
                )
                with self.assertRaises(RuntimeError):
                    provider_selection.verify_request_group(
                        execute, "requests", "worker"
                    )
                self.assertTrue(all(c[0] in {"EXISTS", "XLEN", "XINFO"} for c in calls))

    def test_missing_stream_or_group_requires_proven_new_empty_environment(self):
        for exists in [0, 1]:
            for allow_missing in [False, True]:
                execute, _ = self.command(exists=exists, groups=[])
                if allow_missing:
                    provider_selection.verify_request_group(
                        execute, "requests", "worker", allow_missing=True
                    )
                else:
                    with self.assertRaisesRegex(RuntimeError, "missing|Missing"):
                        provider_selection.verify_request_group(
                            execute, "requests", "worker"
                        )
        execute, _ = self.command(length=1, groups=[])
        with self.assertRaises(RuntimeError):
            provider_selection.verify_request_group(
                execute, "requests", "worker", allow_missing=True
            )

    def test_transport_failure_hides_private_subprocess_output(self):
        from pathlib import Path
        from types import SimpleNamespace
        from unittest.mock import Mock

        dev = SimpleNamespace(
            STATE=Path("/synthetic"),
            REPO=Path("/synthetic-source"),
            PROJECT="synthetic",
            example=lambda path: {
                "Broker__RequestStream": "requests",
                "Broker__RequestGroup": "worker",
            },
            docker=Mock(side_effect=RuntimeError("private-key-do-not-display")),
        )
        with (
            patch.object(provider_selection, "running", return_value="broker"),
            patch.object(provider_selection, "validate_private"),
            patch.object(
                provider_selection,
                "resolve_image_id",
                return_value="sha256:" + "f" * 64,
            ),
            patch.object(Path, "read_bytes", return_value=b"synthetic-password"),
            self.assertRaisesRegex(
                RuntimeError, "Broker verification failed"
            ) as caught,
        ):
            provider_selection.verify_empty_request_stream(dev)
        self.assertNotIn("private-key-do-not-display", str(caught.exception))
        self.assertNotIn("synthetic-password", str(dev.docker.call_args.args))

    def test_probe_uses_only_current_trusted_tooling_not_the_retained_execution_image(
        self,
    ):
        from pathlib import Path
        from types import SimpleNamespace
        from unittest.mock import Mock

        dev = SimpleNamespace(
            STATE=Path("/synthetic"),
            REPO=Path("/synthetic-source"),
            PROJECT="synthetic",
            example=lambda path: {
                "Broker__RequestStream": "requests",
                "Broker__RequestGroup": "worker",
            },
            docker=Mock(
                return_value=b'{"EXISTS":1,"XLEN":13,"XINFO":[["name","worker","pending",0,"lag",0]]}'
            ),
        )
        with (
            patch.object(provider_selection, "running", return_value="broker"),
            patch.object(provider_selection, "validate_private"),
            patch.object(
                provider_selection,
                "resolve_image_id",
                return_value="sha256:" + "f" * 64,
            ),
            patch.object(Path, "read_bytes", return_value=b"synthetic-password\n"),
        ):
            provider_selection.verify_empty_request_stream(dev)
        for call in dev.docker.call_args_list:
            self.assertEqual(call.args[:3], ("docker", "run", "--rm"))
            self.assertIn("sha256:" + "f" * 64, call.args)
            self.assertNotIn("sha256:" + "a" * 64, call.args)
            self.assertNotIn("/run/azure-input", " ".join(call.args))
            self.assertNotIn("azure.env", " ".join(call.args))
            self.assertEqual(call.kwargs["data"], b"synthetic-password\n")


class CloudCapabilityTests(SelectionFixture, unittest.TestCase):
    def test_preparation_activates_capability_through_the_guarded_transition(self):
        with patch.object(provider_selection, "select_provider") as select:
            from test_cloud_onboarding import ROOT, load

            cloud = load("capability_cloud", ROOT / "scripts/docker/cloud_onboarding.py")
            cloud.enable_cloud_capability(self.dev)
        select.assert_called_once_with(self.dev, None, enable_cloud=True)

    def test_local_default_with_cloud_capability_uses_both_provider_overlay(self):
        before = (self.state / "azure.env").read_bytes()
        provider_selection.select_provider(self.dev, "local", enable_cloud=True)
        self.assertEqual(self.dev.selected_provider(), "local")
        self.assertTrue(self.dev.cloud_recovery_enabled())
        self.assertEqual((self.state / "azure.env").read_bytes(), before)
        self.assertIn(
            str(self.dev.REPO / "docker/compose/compose.cloud.yaml"),
            self.dev.compose("config"),
        )
        provider_selection.select_provider(self.dev, "local")
        self.assertTrue(self.dev.cloud_recovery_enabled())

    def test_explicit_cloud_preparation_does_not_accept_an_open_submission_gate(self):
        path = self.state / "azure.env"
        path.write_text(
            path.read_text().replace(
                "SubmissionPaused='true'", "SubmissionPaused='false'"
            )
        )
        with self.assertRaisesRegex(RuntimeError, "Pause"):
            provider_selection.select_provider(self.dev, "local", enable_cloud=True)
        self.assertFalse(self.dev.cloud_recovery_enabled())

    def test_refresh_and_activation_do_not_need_the_previous_execution_image(self):
        from test_cloud_onboarding import ROOT, load

        cloud = load(
            "refresh_capability_cloud", ROOT / "scripts/docker/cloud_onboarding.py"
        )
        old_policy = cloud.accepted_policy(self.dev)
        old_bytes = {p.name: p.read_bytes() for p in old_policy.iterdir()}
        self.image = "sha256:" + "f" * 64
        self.manifest = self.manifest.replace(b'"Synthetic"', b'"Rebuilt"')
        self.model["services"]["ocr-service"]["environment"][
            "Ocr__PolicyManifestSha256"
        ] = hashlib.sha256(self.manifest).hexdigest()
        from types import SimpleNamespace
        from unittest.mock import Mock

        self.dev.write(
            "provider.json",
            json.dumps({"version": 1, "provider": "local", "azure_recovery": True}),
        )
        paper = SimpleNamespace(
            REPO=self.state / "paperless-ngx",
            compose=lambda *args: list(args),
            docker=Mock(return_value=b""),
        )
        refreshes = []
        original_run = self.dev.run

        def run(args, **kwargs):
            if args[-1] == "--refresh-provider":
                refreshes.append(args)
                return b""
            return original_run(args, **kwargs)

        with (
            patch.object(
                provider_selection,
                "running",
                side_effect=lambda dev, service: (
                    "infra" if service in {"ocr-db", "g5-broker"} else ""
                ),
            ),
            patch.object(
                provider_selection, "paperless_integration", return_value=paper
            ),
            patch.object(self.dev, "run", side_effect=run),
            patch.object(provider_selection, "scalar", return_value=0),
            patch.object(provider_selection, "verify_empty_request_stream") as broker,
        ):
            cloud.prepare_cloud(self.dev, refresh=True)
        broker.assert_called_once_with(self.dev, allow_missing=True)
        self.assertEqual(len(refreshes), 1)
        self.assertEqual(
            refreshes[0][-2:],
            [str(paper.REPO / "scripts/docker/integrate.py"), "--refresh-provider"],
        )
        self.assertEqual(
            {p.name: p.read_bytes() for p in old_policy.iterdir()}, old_bytes
        )
        self.assertNotEqual(cloud.accepted_policy(self.dev), old_policy)
        self.assertTrue(self.dev.cloud_recovery_enabled())
        self.assertEqual(self.dev.selected_provider(), "local")
        inspections = [
            args[-1] for args in self.commands if args[1:3] == ("image", "inspect")
        ]
        self.assertTrue(inspections)
        self.assertNotIn("sha256:" + "a" * 64, inspections)


@unittest.skipUnless(
    shutil.which("redis-server") and shutil.which("redis-cli"),
    "Local Streams fixture tools unavailable",
)
class LiveBrokerMetadataTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="sd6-policy-streams-")
        self.addCleanup(self.temp.cleanup)
        root = Path(self.temp.name)
        self.socket = root / "broker.sock"
        source = root / "source.acl"
        source.write_text(
            "user default on nopass ~* +@all\nuser ocr_worker reset on #"
            + hashlib.sha256(b"synthetic").hexdigest()
            + " resetchannels -@all (~requests +xreadgroup)\n"
        )
        awk = (
            Path(provider_selection.__file__).parents[2]
            / "docker/broker-policy-acl.awk"
        )
        result = subprocess.run(
            ["awk", "-v", "request=requests", "-f", str(awk), str(source)],
            capture_output=True,
            check=True,
        )
        acl = root / "users.acl"
        acl.write_bytes(result.stdout)
        self.server = subprocess.Popen(
            [
                "redis-server",
                "--port",
                "0",
                "--unixsocket",
                str(self.socket),
                "--save",
                "",
                "--appendonly",
                "no",
                "--aclfile",
                str(acl),
            ],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        self.addCleanup(self.stop)
        for _ in range(100):
            if self.socket.exists():
                return
            if self.server.poll() is not None:
                self.fail("Isolated broker failed to start")
            time.sleep(0.01)
        self.fail("Isolated broker socket unavailable")

    def stop(self):
        if self.server.poll() is None:
            self.server.terminate()
            self.server.wait(timeout=5)

    def command(self, *args, probe=False):
        command = ["redis-cli", "-s", str(self.socket), "-e", "--json"]
        environment = dict(os.environ)
        if probe:
            command += ["--user", "policy_probe"]
            environment["REDISCLI_AUTH"] = "synthetic"
        result = subprocess.run(
            [*command, *map(str, args)],
            env=environment,
            capture_output=True,
            check=False,
        )
        if result.returncode:
            raise RuntimeError("Isolated command rejected")
        return json.loads(result.stdout)

    def state(self):
        consumers = self.command("XINFO", "CONSUMERS", "requests", "worker")
        delivery_consumers = [
            {
                key: value
                for key, value in consumer.items()
                if key not in {"idle", "inactive"}
            }
            for consumer in consumers
        ]
        return [
            self.command("XRANGE", "requests", "-", "+"),
            self.command("XINFO", "GROUPS", "requests"),
            self.command("XPENDING", "requests", "worker"),
            delivery_consumers,
        ]

    def verify(self):
        import io
        import socket
        from types import SimpleNamespace

        import broker_policy_probe

        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as connection:
            connection.settimeout(2)
            connection.connect(str(self.socket))
            with (
                connection.makefile("rwb") as stream,
                patch.object(
                    broker_policy_probe.sys,
                    "stdin",
                    SimpleNamespace(buffer=io.BytesIO(b"synthetic\n")),
                ),
            ):
                observed = broker_policy_probe.metadata(stream, "requests")
        provider_selection.verify_request_group(
            lambda *parts: observed[parts[0]], "requests", "worker"
        )

    def test_read_only_probe_preserves_offsets_pending_consumers_and_contents(self):
        self.command("XGROUP", "CREATE", "requests", "worker", "0", "MKSTREAM")
        before = self.state()
        self.verify()
        self.assertEqual(self.state(), before)
        message = self.command("XADD", "requests", "*", "event", "synthetic")
        before = self.state()
        with self.assertRaisesRegex(RuntimeError, "Pending or unread"):
            self.verify()
        self.assertEqual(self.state(), before)
        self.command(
            "XREADGROUP",
            "GROUP",
            "worker",
            "existing-consumer",
            "STREAMS",
            "requests",
            ">",
        )
        before = self.state()
        with self.assertRaisesRegex(RuntimeError, "Pending or unread"):
            self.verify()
        self.assertEqual(self.state(), before)
        self.command("XACK", "requests", "worker", message)
        before = self.state()
        self.verify()
        self.assertEqual(self.state(), before)

    def test_probe_identity_cannot_mutate_or_read_other_keys(self):
        self.command("XGROUP", "CREATE", "requests", "worker", "0", "MKSTREAM")
        for args in [
            ("XADD", "requests", "*", "event", "synthetic"),
            ("XREADGROUP", "GROUP", "worker", "probe", "STREAMS", "requests", ">"),
            ("XACK", "requests", "worker", "1-0"),
            ("XGROUP", "DESTROY", "requests", "worker"),
            ("XLEN", "other"),
            ("XINFO", "STREAM", "requests"),
            ("ACL", "LIST"),
        ]:
            with self.subTest(command=args[0]), self.assertRaises(RuntimeError):
                self.command(*args, probe=True)


class BrokerProbeTransportTests(unittest.TestCase):
    def test_probe_uses_authenticated_metadata_commands_only(self):
        import io
        from types import SimpleNamespace
        from unittest.mock import Mock

        import broker_policy_probe

        stream = Mock()
        with (
            patch.object(
                broker_policy_probe.sys,
                "stdin",
                SimpleNamespace(buffer=io.BytesIO(b"synthetic-password\n")),
            ),
            patch.object(
                broker_policy_probe, "read_response", side_effect=["OK", 1, 0, []]
            ),
        ):
            observed = broker_policy_probe.metadata(stream, "requests")
        self.assertEqual(observed, {"EXISTS": 1, "XLEN": 0, "XINFO": []})
        sent = b"".join(call.args[0] for call in stream.write.call_args_list)
        for required in [
            b"AUTH",
            b"policy_probe",
            b"EXISTS",
            b"XLEN",
            b"XINFO",
            b"GROUPS",
        ]:
            self.assertIn(required, sent)
        for forbidden in [b"XREADGROUP", b"XACK", b"XGROUP", b"XAUTOCLAIM", b"XADD"]:
            self.assertNotIn(forbidden, sent)

    def test_probe_keeps_standard_ca_and_hostname_verification(self):
        import broker_policy_probe

        with (
            patch.object(broker_policy_probe.ssl, "create_default_context") as context,
            patch.object(broker_policy_probe.socket, "create_connection"),
            patch.object(broker_policy_probe, "metadata", return_value={}),
            patch.dict(os.environ, {"REQUEST_STREAM": "requests"}),
            patch("builtins.print"),
        ):
            broker_policy_probe.main()
        context.assert_called_once_with(cafile="/ca.pem")
        self.assertEqual(
            context.return_value.wrap_socket.call_args.kwargs,
            {"server_hostname": "g5-broker"},
        )

    def test_server_errors_never_expose_their_private_response(self):
        import io

        import broker_policy_probe

        for response in [
            b"-private-server-error\r\n",
            b"$10001\r\n",
            b"$5\r\nshort",
            b"malformed",
        ]:
            with (
                self.subTest(response=response),
                self.assertRaises((RuntimeError, ValueError)) as caught,
            ):
                broker_policy_probe.read_response(io.BytesIO(response))
            self.assertNotIn("private-server-error", str(caught.exception))


if __name__ == "__main__":
    unittest.main()
