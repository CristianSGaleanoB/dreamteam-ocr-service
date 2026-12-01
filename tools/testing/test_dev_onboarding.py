"""Black-box onboarding checks; optional disposable G3 container qualification.

Run on a Linux host whose UID map includes 999, 1000 and 1654 (POSIX ACL tests).
Synthetic manifest pins below exercise configuration only, never claim image qualification.
Set SD6_OCR_TRUST_PROBE to a published OcrService.Trust.Probe directory to run the
offline container case against SD6_OCR_TRUST_IMAGE (default: development image).
That case creates disposable containers only, with fresh test credentials.
"""

import errno
import hashlib
import importlib.util
import io
import json
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

SERVICE = Path(__file__).resolve().parents[2]
WORKSPACE = SERVICE.parent


@unittest.skipUnless(
    (WORKSPACE / "paperless-ngx").is_dir(), "Paperless source not available"
)
class PaperlessPortTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="sd6-paperless-port-")
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.clone = self.root / "paperless-ngx"
        source = WORKSPACE / "paperless-ngx"
        shutil.copytree(
            source / "scripts/docker",
            self.clone / "scripts/docker",
            ignore=shutil.ignore_patterns("__pycache__"),
        )
        (self.clone / "docker/compose").mkdir(parents=True)
        for path in (source / "docker/compose").iterdir():
            if path.is_file() and path.suffix in [".yaml", ".yml"]:
                shutil.copy2(path, self.clone / "docker/compose" / path.name)
        shutil.copy2(source / "Dockerfile", self.clone / "Dockerfile")
        self.state = self.root / "private state"
        self.environment = dict(
            os.environ,
            SD6_PAPERLESS_DEV_STATE=str(self.state),
            PYTHONDONTWRITEBYTECODE="1",
        )
        self.environment.pop("SD6_WEB_PORT", None)

    def invoke(self, action, **overrides):
        return subprocess.run(
            [str(self.clone / "scripts/docker" / (action + ".sh"))],
            cwd="/tmp",
            env=dict(self.environment, **overrides),
            capture_output=True,
            text=True,
            check=False,
        )

    def module(self):
        spec = importlib.util.spec_from_file_location(
            "paperless_port_fixture", self.clone / "scripts/docker/deployment.py"
        )
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        return module

    def model(self):
        with patch.dict(os.environ, self.environment, clear=True):
            module = self.module()
            return json.loads(
                module.docker(*module.compose("config", "--format", "json"))
            )

    def test_default_binding_url_and_login_use_18000(self):
        result = self.invoke("setup")
        self.assertEqual(result.returncode, 0, result.stderr)
        model = self.model()
        port = model["services"]["webserver"]["ports"][0]
        self.assertEqual(
            (port["host_ip"], str(port["published"]), port["target"]),
            ("127.0.0.1", "18000", 8000),
        )
        self.assertEqual(
            model["services"]["webserver"]["environment"]["PAPERLESS_URL"],
            "http://localhost:18000",
        )
        self.assertTrue(
            (self.state / "login.txt")
            .read_text()
            .startswith("URL: http://localhost:18000\n")
        )

    def test_explicit_override_is_saved_without_exporting_it_again(self):
        result = self.invoke("setup", SD6_WEB_PORT="18010")
        self.assertEqual(result.returncode, 0, result.stderr)
        model = self.model()
        self.assertEqual(
            str(model["services"]["webserver"]["ports"][0]["published"]), "18010"
        )
        self.assertEqual(
            model["services"]["webserver"]["environment"]["PAPERLESS_URL"],
            "http://localhost:18010",
        )
        self.assertTrue(
            (self.state / "login.txt")
            .read_text()
            .startswith("URL: http://localhost:18010\n")
        )

    def test_old_generated_state_keeps_its_port_and_credentials(self):
        self.assertEqual(self.invoke("setup", SD6_WEB_PORT="18010").returncode, 0)
        path = self.state / "compose.env"
        path.write_text(
            "\n".join(
                line
                for line in path.read_text().splitlines()
                if not line.startswith("SD6_WEB_PORT=")
            )
            + "\n"
        )
        record = json.loads((self.state / "ready.json").read_text())
        record["files"]["compose.env"] = hashlib.sha256(path.read_bytes()).hexdigest()
        (self.state / "ready.json").write_text(json.dumps(record))
        before = {p.name: p.read_bytes() for p in self.state.iterdir()}
        self.assertEqual(self.invoke("setup").returncode, 0)
        self.assertTrue(
            before == {p.name: p.read_bytes() for p in self.state.iterdir()},
            "Existing generated state was modified",
        )
        self.assertEqual(
            str(self.model()["services"]["webserver"]["ports"][0]["published"]), "18010"
        )

    def test_changed_override_is_refused_without_modifying_state(self):
        self.assertEqual(self.invoke("setup").returncode, 0)
        before = {p.name: p.read_bytes() for p in self.state.iterdir()}
        result = self.invoke("config", SD6_WEB_PORT="18010")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Existing state uses port 18000", result.stderr)
        self.assertTrue(
            before == {p.name: p.read_bytes() for p in self.state.iterdir()},
            "Port conflict changed generated credentials",
        )

    def test_invalid_port_is_refused_before_generating_state(self):
        for value in ["0", "65536", "not-a-port"]:
            with self.subTest(value=value):
                result = self.invoke("setup", SD6_WEB_PORT=value)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("between 1 and 65535", result.stderr)
                self.assertFalse(self.state.exists())

    def test_busy_port_has_clear_error_and_never_starts_containers(self):
        with patch.dict(os.environ, self.environment, clear=True):
            module = self.module()
            with (
                patch.object(
                    module, "config", return_value={"services": {"webserver": {}}}
                ),
                patch.object(module, "claim"),
                patch.object(module, "docker", return_value=b"") as calls,
                patch.object(module.socket, "socket") as sockets,
                patch.object(module.sys, "argv", ["deployment.py", "up"]),
            ):
                sockets.return_value.__enter__.return_value.bind.side_effect = OSError(
                    errno.EADDRINUSE, "busy"
                )
                with self.assertRaisesRegex(
                    RuntimeError, "Port 127.0.0.1:18000 is already in use"
                ):
                    module.main()
                self.assertFalse(
                    any("up" in call.args for call in calls.call_args_list)
                )

    def test_port_probe_accepts_time_wait_without_accepting_an_active_listener(self):
        import socket

        module = self.module()
        with socket.socket() as listener:
            listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            listener.bind(("127.0.0.1", 0))
            port = listener.getsockname()[1]
            listener.listen()
            with socket.create_connection(("127.0.0.1", port)) as client:
                connection, _ = listener.accept()
                with connection:
                    connection.shutdown(socket.SHUT_WR)
                    self.assertEqual(client.recv(1), b"")
        with patch.object(module, "web_port", return_value=port):
            module.check_port_available()

    def test_conflict_probe_uses_saved_override(self):
        self.assertEqual(self.invoke("setup", SD6_WEB_PORT="18010").returncode, 0)
        with patch.dict(os.environ, self.environment, clear=True):
            module = self.module()
            with patch.object(module.socket, "socket") as sockets:
                module.check_port_available()
                sockets.return_value.__enter__.return_value.bind.assert_called_once_with(
                    ("127.0.0.1", 18010)
                )

    def test_status_probes_saved_override(self):
        self.assertEqual(self.invoke("setup", SD6_WEB_PORT="18010").returncode, 0)
        with patch.dict(os.environ, self.environment, clear=True):
            module = self.module()

            def fake_docker(*args, **kwargs):
                if "inspect" in args:
                    return b'{"Running":true}'
                return b"owned-container" if "-q" in args else b""

            with (
                patch.object(
                    module, "config", return_value={"services": {"webserver": {}}}
                ),
                patch.object(module, "claim"),
                patch.object(module, "docker", side_effect=fake_docker),
                patch.object(module.urllib.request, "urlopen") as request,
                patch.object(module.sys, "stdout", io.StringIO()),
                patch.object(module.sys, "argv", ["deployment.py", "status"]),
            ):
                request.return_value.__enter__.return_value.status = 200
                module.main()
                request.assert_called_once_with("http://127.0.0.1:18010/", timeout=10)


class OnboardingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        port_environment = patch.dict(os.environ, {"SD6_WEB_PORT": "18000"})
        port_environment.start()
        cls.addClassCleanup(port_environment.stop)
        cls.temp = tempfile.TemporaryDirectory(prefix="sd6-onboarding-tests-")
        cls.root = Path(cls.temp.name)
        cls.clones = {}
        cls.states = {}
        for repo, variable in [
            ("ocr-service", "SD6_OCR_DEV_STATE"),
            ("paperless-ngx", "SD6_PAPERLESS_DEV_STATE"),
        ]:
            source = WORKSPACE / repo
            if not source.is_dir():
                continue
            clone = cls.root / ("isolated " + repo) / repo

            def copy(relative, source=source, clone=clone):
                src, dst = source / relative, clone / relative
                if src.is_file():
                    dst.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(src, dst)
                else:
                    shutil.copytree(
                        src, dst, ignore=shutil.ignore_patterns("__pycache__")
                    )

            for relative in [
                "scripts/docker",
                "scripts/dev",
                ".env.example",
                "Dockerfile",
            ]:
                copy(relative)
            for path in (source / "docker/compose").iterdir():
                if path.is_file() and path.suffix in [".yaml", ".yml"]:
                    copy(path.relative_to(source))
            if repo == "ocr-service":
                for relative in [
                    "docker/keycloak/ocr-realm.json",
                    "docker/manifests",
                    "docker/broker-policy-acl.awk",
                ]:
                    copy(relative)
            else:
                copy("PaperlessAcl/.env.example")
            (clone / ".env").write_text(
                "SENTINEL_PRIVATE_VALUE=never-copy-this-local-secret\n"
            )
            state = cls.root / (repo + " state")
            env = dict(
                os.environ, **{variable: str(state)}, PYTHONDONTWRITEBYTECODE="1"
            )
            cls.clones[repo] = clone
            cls.states[repo] = state
            cls.environments = getattr(cls, "environments", {})
            cls.environments[repo] = env
            result = cls.invoke(repo, "setup")
            if result.returncode:
                raise RuntimeError(result.stderr)

    @classmethod
    def tearDownClass(cls):
        cls.temp.cleanup()

    @classmethod
    def invoke(cls, repo, action, *args):
        return subprocess.run(
            [str(cls.clones[repo] / "scripts/docker" / (action + ".sh")), *args],
            cwd="/tmp",
            env=cls.environments[repo],
            capture_output=True,
            text=True,
            check=False,
        )

    def hashes(self, state):
        return {
            str(p.relative_to(state)): hashlib.sha256(p.read_bytes()).hexdigest()
            for p in state.rglob("*")
            if p.is_file()
        }

    def load_dev(self, repo):
        variable = (
            "SD6_OCR_DEV_STATE" if repo == "ocr-service" else "SD6_PAPERLESS_DEV_STATE"
        )
        with patch.dict(os.environ, {variable: str(self.states[repo])}):
            spec = importlib.util.spec_from_file_location(
                "isolated_dev", self.clones[repo] / "scripts/docker/deployment.py"
            )
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
        return module

    def resolved_model(self, repo):
        module = self.load_dev(repo)
        profile = ["--profile", "migration"] if repo == "ocr-service" else []
        return json.loads(
            module.docker(*module.compose(*profile, "config", "--format", "json"))
        )

    def bound_path(self, model, service, container_path):
        target = Path(container_path)
        mounts = [
            mount
            for mount in model["services"][service].get("volumes", [])
            if mount["type"] == "bind" and target.is_relative_to(Path(mount["target"]))
        ]
        self.assertTrue(bool(mounts), service + " has no bind for " + str(target))
        mount = max(mounts, key=lambda item: len(item["target"]))
        host = Path(mount["source"]) / target.relative_to(Path(mount["target"]))
        self.assertTrue(host.exists(), "A runtime bind input was not provisioned")
        return host

    def assert_acl_trust_runtime(self, service):
        """Exercise the actual integration entrypoint, not just bind readability."""
        args = [
            "docker",
            "run",
            "--rm",
            "--network",
            "none",
            "--read-only",
            "--user",
            "1654:1654",
            "--cap-drop=ALL",
            "--security-opt=no-new-privileges",
            "--tmpfs",
            "/tmp:rw,noexec,nosuid,nodev,mode=1777",
        ]
        for mount in service["volumes"]:
            if mount["target"] in ["/run/ocr-public", "/run/ocr-acl"]:
                self.assertTrue(mount["read_only"])
                args += [
                    "--mount",
                    f"type=bind,src={mount['source']},dst={mount['target']},readonly",
                ]
        for mount in service.get("tmpfs", []):
            args += ["--tmpfs", mount]
        args += [
            "--mount",
            "type=bind,src="
            + str(Path(os.environ["SD6_OCR_TRUST_PROBE"]).resolve())
            + ",dst=/probe,readonly",
        ]
        runtime = service["environment"]
        env = {
            "Trust__Enabled": "true",
            "Probe__Party": "paperless-acl",
            "Acl__G5__Runtime__SigningKeyFile": runtime[
                "Acl__G5__Runtime__SigningKeyFile"
            ],
        }
        for target, source in {
            "Environment": "Environment",
            "RegistryPath": "RegistryFile",
            "RegistrySha256": "RegistryDigest",
            "SigningKeyPath": "SigningKeyFile",
            "KeyId": "KeyId",
        }.items():
            env["Trust__" + target] = runtime["Acl__G5__Runtime__" + source]

        def probe(stage=True, overrides=None):
            invocation = args.copy()
            entrypoint = service.get("entrypoint") if stage else None
            if entrypoint:
                entrypoint = [argument.replace("$$", "$") for argument in entrypoint]
                invocation += ["--entrypoint", entrypoint[0]]
                command = entrypoint[1:] + [
                    "dotnet",
                    "/probe/OcrService.Trust.Probe.dll",
                ]
            else:
                invocation += ["--entrypoint", "dotnet"]
                command = ["/probe/OcrService.Trust.Probe.dll"]
            for key, value in dict(env, **(overrides or {})).items():
                invocation += ["--env", key + "=" + str(value)]
            return subprocess.run(
                invocation
                + [os.environ.get("SD6_OCR_TRUST_IMAGE", "ocr/ocr-service:local")]
                + command,
                capture_output=True,
                text=True,
                timeout=30,
                check=False,
            )

        result = probe()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("PASS: G3", result.stdout)
        result = probe(stage=False)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("TRUST_SIGNING_KEY", result.stdout)
        for overrides, code in [
            ({"Trust__RegistrySha256": "0" * 64}, "TRUST_REGISTRY_DIGEST"),
            ({"Trust__KeyId": "unknown-key"}, "TRUST_KEY_UNKNOWN"),
        ]:
            result = probe(overrides=overrides)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn(code, result.stdout)

    @unittest.skipUnless(
        os.environ.get("SD6_OCR_TRUST_PROBE"),
        "Opt-in real .NET/container G3 qualification",
    )
    def test_generated_trust_with_real_dotnet_as_runtime_uid(self):
        model = self.resolved_model("ocr-service")
        service = model["services"]["ocr-service"]
        state = self.states["ocr-service"]
        before = self.hashes(state)
        args = [
            "docker",
            "run",
            "--rm",
            "--network",
            "none",
            "--read-only",
            "--user",
            "1654:1654",
            "--cap-drop=ALL",
            "--security-opt=no-new-privileges",
            "--tmpfs",
            "/tmp:rw,noexec,nosuid,nodev,mode=1777",
        ]
        for mount in service["volumes"]:
            if mount["target"] in ["/run/ocr-public", "/run/ocr-worker"]:
                self.assertTrue(mount["read_only"])
                args += [
                    "--mount",
                    f"type=bind,src={mount['source']},dst={mount['target']},readonly",
                ]
        for mount in service.get("tmpfs", []):
            args += ["--tmpfs", mount]
        args += [
            "--mount",
            "type=bind,src="
            + str(Path(os.environ["SD6_OCR_TRUST_PROBE"]).resolve())
            + ",dst=/probe,readonly",
        ]
        direct_args = args.copy()
        entrypoint = service.get("entrypoint")
        if entrypoint:
            # `compose config` retains escaped dollars for round-tripping YAML;
            # emulate Compose's container creation when calling docker directly.
            entrypoint = [argument.replace("$$", "$") for argument in entrypoint]
            args += ["--entrypoint", entrypoint[0]]
            command = entrypoint[1:] + ["dotnet", "/probe/OcrService.Trust.Probe.dll"]
        else:
            args += ["--entrypoint", "dotnet"]
            command = ["/probe/OcrService.Trust.Probe.dll"]
        image = os.environ.get("SD6_OCR_TRUST_IMAGE", "ocr/ocr-service:local")

        def probe(overrides=None, stage=True):
            env = {
                key: value
                for key, value in service["environment"].items()
                if key.startswith("Trust__")
            }
            env.update(overrides or {})
            invocation = (
                args.copy() if stage else direct_args + ["--entrypoint", "dotnet"]
            )
            for key, value in env.items():
                invocation += ["--env", key + "=" + str(value)]
            target = command if stage else ["/probe/OcrService.Trust.Probe.dll"]
            return subprocess.run(
                invocation + [image] + target,
                capture_output=True,
                text=True,
                check=False,
            )

        result = probe()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("PASS: G3", result.stdout)
        # The ACL-readable transport key must still be rejected by G3 directly.
        # Only the private owner-only copy satisfies the existing contract.
        result = probe(stage=False)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("TRUST_SIGNING_KEY", result.stdout)
        for overrides, code in [
            ({"Trust__RegistrySha256": "0" * 64}, "TRUST_REGISTRY_DIGEST"),
            ({"Trust__Environment": "wrong-environment"}, "TRUST_ENVIRONMENT"),
            ({"Trust__KeyId": "unknown-key"}, "TRUST_KEY_UNKNOWN"),
            ({"Trust__RegistryPath": "relative.json"}, "TRUST_OPTIONS"),
        ]:
            with self.subTest(expected=code):
                result = probe(overrides)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(code, result.stdout)
        self.assertEqual(
            before,
            self.hashes(state),
            "Container qualification changed generated inputs",
        )
        self.assertEqual(self.invoke("ocr-service", "setup").returncode, 0)
        self.assertEqual(
            before, self.hashes(state), "Repeated setup replaced generated credentials"
        )

    def test_generated_ocr_files_and_mounts_need_no_historical_directory(self):
        model = self.resolved_model("ocr-service")
        state = self.states["ocr-service"]
        self.assertTrue(
            "ocr-env-export" not in json.dumps(model), "Historical path selected"
        )
        for service in model["services"].values():
            for mount in service.get("volumes", []):
                if mount["type"] == "bind":
                    source = Path(mount["source"])
                    self.assertTrue(source.exists(), "Missing host bind input")
                    self.assertTrue(
                        source.is_relative_to(state)
                        or source.is_relative_to(self.clones["ocr-service"]),
                        "Bind source depends on unprepared external state",
                    )
        env = model["services"]["ocr-service"]["environment"]
        expected = {
            "Broker__PasswordFile": "inputs/worker/broker-password",
            "Broker__CertificateAuthorityFile": "inputs/public/ca.pem",
            "Trust__RegistryPath": "inputs/public/trust-registry.json",
            "Trust__SigningKeyPath": "inputs/worker/event-signing.pem",
            "SSL_CERT_FILE": "inputs/public/ca.pem",
            "Artifacts__Root": "artifacts",
        }
        for key, relative in expected.items():
            self.assertEqual(
                self.bound_path(model, "ocr-service", env[key]), state / relative
            )
        registry_path = self.bound_path(
            model, "ocr-service", env["Trust__RegistryPath"]
        )
        self.assertTrue(
            hashlib.sha256(registry_path.read_bytes()).hexdigest()
            == env["Trust__RegistrySha256"],
            "Generated registry does not match injected digest",
        )
        for service, key, relative in [
            ("keycloak", "KC_HTTPS_CERTIFICATE_FILE", "inputs/keycloak/server.crt"),
            ("keycloak", "KC_HTTPS_CERTIFICATE_KEY_FILE", "inputs/keycloak/server.key"),
            ("ocr-db", "POSTGRES_PASSWORD_FILE", "inputs/postgres/admin-password"),
        ]:
            path = model["services"][service]["environment"][key]
            self.assertEqual(self.bound_path(model, service, path), state / relative)
        for target, relative in [
            ("/run/converter-tls/server.crt", "inputs/converters/server.crt"),
            ("/run/converter-tls/server.key", "inputs/converters/server.key"),
        ]:
            self.assertEqual(
                self.bound_path(model, "ocr-converters", target), state / relative
            )
        sql = self.bound_path(
            model, "ocr-db", "/docker-entrypoint-initdb.d/10-roles.sql"
        ).read_text()
        for service, role in [("ocr-service", "runtime"), ("ocr-migrate", "migrator")]:
            connection = model["services"][service]["environment"][
                "ConnectionStrings__OcrDb"
            ]
            settings = dict(
                part.split("=", 1) for part in connection.split(";") if "=" in part
            )
            self.assertEqual(settings["Username"], "ocr_" + role)
            self.assertTrue(
                "PASSWORD '" + settings["Password"] + "'" in sql,
                "Injected database credential does not match bootstrap SQL",
            )
            self.assertEqual(
                self.bound_path(model, service, settings["Root Certificate"]),
                state / "inputs/public/ca.pem",
            )
        iam = model["services"]["keycloak"]["environment"]
        self.assertTrue(
            iam["KC_DB_PASSWORD"]
            == model["services"]["postgres"]["environment"]["POSTGRES_PASSWORD"],
            "IAM and its database credentials differ",
        )
        realm = json.loads(
            self.bound_path(
                model, "keycloak", "/opt/keycloak/data/import/ocr-svc6-realm.json"
            ).read_text()
        )
        for client in realm["clients"]:
            if "secret" in client:
                self.assertTrue(
                    client["secret"].startswith("${")
                    and client["secret"].endswith("}"),
                    "Realm import has a literal machine credential",
                )
                self.assertTrue(
                    bool(iam.get(client["secret"][2:-1])),
                    "Realm credential was not injected",
                )
        for directory in ["acl", "worker"]:
            credential = (state / "inputs" / directory / "broker-password").read_bytes()
            self.assertTrue(
                "#" + hashlib.sha256(credential).hexdigest()
                in (state / "inputs/valkey/users.acl").read_text(),
                "Broker credential does not match generated native grant",
            )

    def test_search_api_receives_generated_pagination_key(self):
        # search.env is only a Compose --env-file (interpolation source), so the
        # key reaches the container only through an explicit environment mapping.
        # Runs like the wrapper does (script directory first on sys.path) and
        # reports booleans only, so the generated key is never printed.
        import sys

        probe = (
            "import base64, json, deployment as d\n"
            "key = d.example(d.STATE / 'search.env')['CandidatePagination__Key']\n"
            "env = d.model()['services']['search-api']['environment']\n"
            "print(json.dumps({'valid': len(base64.b64decode(key, validate=True)) == 32,"
            " 'mapped': env.get('CandidatePagination__Key') == key}))\n"
        )
        result = subprocess.run(
            [sys.executable, "-c", probe],
            cwd=self.clones["ocr-service"] / "scripts/docker",
            env=self.environments["ocr-service"],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(result.returncode, 0, result.stderr[-500:])
        self.assertEqual(
            json.loads(result.stdout.splitlines()[-1]),
            {"valid": True, "mapped": True},
            "search-api does not receive the generated pagination key",
        )

    def test_observability_stack_gets_a_private_grafana_login(self):
        state = self.states["ocr-service"]
        env, login = state / "observability.env", state / "grafana-login.txt"
        for path in (env, login):
            self.assertTrue(path.is_file(), path.name)
            self.assertEqual(path.stat().st_mode & 0o077, 0, path.name)
        password = env.read_text().split("=", 1)[1].strip().strip("'")
        self.assertIn("password: " + password, login.read_text())
        result = subprocess.run(
            [
                "docker",
                "compose",
                "--env-file",
                str(env),
                "-f",
                str(SERVICE / "prototype/observability/docker-compose.yml"),
                "config",
                "--format",
                "json",
            ],
            env=dict(
                os.environ,
                SD6_OBS_IAM_NETWORK="sd6-test_iam",
                SD6_OBS_CA_FILE=str(state / "inputs/public/ca.pem"),
            ),
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(result.returncode, 0, result.stderr[-500:])
        model = json.loads(result.stdout)
        self.assertEqual(
            set(model["services"]),
            {"prometheus", "blackbox", "docker-stats", "loki", "alloy", "grafana"},
        )
        # Compose --env-file only interpolates: the login must be mapped explicitly.
        self.assertEqual(
            model["services"]["grafana"]["environment"]["GF_SECURITY_ADMIN_PASSWORD"],
            password,
        )
        published = [
            port
            for service in model["services"].values()
            for port in service.get("ports", [])
        ]
        self.assertTrue(published)
        self.assertTrue(all(port["host_ip"] == "127.0.0.1" for port in published))

    @unittest.skipUnless(
        (WORKSPACE / "paperless-ngx").is_dir(), "Paperless source not available"
    )
    def test_paperless_generated_login_database_and_named_volumes_match(self):
        model = self.resolved_model("paperless-ngx")
        env = model["services"]["webserver"]["environment"]
        self.assertTrue(
            "ocr-env-export" not in json.dumps(model), "Historical path selected"
        )
        self.assertTrue(
            not any("/run/ocr-django" in str(value) for value in env.values()),
            "Standalone Django still depends on historical mounted secrets",
        )
        self.assertTrue(
            env["PAPERLESS_DBPASS"]
            == model["services"]["db"]["environment"]["POSTGRES_PASSWORD"],
            "Generated Django/database passwords differ",
        )
        login = (self.states["paperless-ngx"] / "login.txt").read_text()
        self.assertTrue(
            "Password: " + env["PAPERLESS_ADMIN_PASSWORD"] + "\n" in login,
            "Login instructions do not match initialized admin credential",
        )
        self.assertEqual(env["PAPERLESS_ADMIN_USER"], "admin")
        for target in ["data", "media", "export", "consume"]:
            mounts = model["services"]["webserver"]["volumes"]
            selected = [
                mount
                for mount in mounts
                if mount["target"] == "/usr/src/paperless/" + target
            ]
            self.assertEqual(len(selected), 1)
            self.assertEqual(selected[0]["type"], "volume")
            self.assertTrue(
                selected[0]["source"] in model["volumes"],
                "Persistence volume not declared",
            )

    def test_measured_pin_requires_matching_manifest_bytes(self):
        module = self.load_dev("ocr-service")
        isolated = self.root / "pin-only-fixture"
        (isolated / "build").mkdir(parents=True)
        module.STATE = isolated
        data = b'{"synthetic_manifest":true}\n'
        config = {
            "services": {
                "ocr-service": {
                    "environment": {
                        "Engine__MultiformatManifestSha256": hashlib.sha256(
                            data
                        ).hexdigest()
                    }
                }
            }
        }
        with self.assertRaises(RuntimeError):
            module.measured_pin(config)
        (isolated / "build/multiformat-manifest.json").write_bytes(data)
        module.measured_pin(config)
        (isolated / "build/multiformat-manifest.json").write_bytes(data + b" ")
        with self.assertRaises(RuntimeError):
            module.measured_pin(config)

    def test_unsafe_private_env_permissions_are_refused_without_repair(self):
        for repo, name in [
            ("ocr-service", "iam.env"),
            ("paperless-ngx", "paperless.env"),
        ]:
            if repo not in self.states:
                continue
            path = self.states[repo] / name
            before = path.read_bytes()
            path.chmod(0o644)
            try:
                self.assertNotEqual(self.invoke(repo, "setup").returncode, 0)
                self.assertEqual(path.read_bytes(), before)
                self.assertEqual(path.stat().st_mode & 0o777, 0o644)
            finally:
                path.chmod(0o600)

    def test_wrapper_output_redacts_generated_secret_values(self):
        for repo in self.states:
            module = self.load_dev(repo)
            secret = "1a" * 32
            output = io.BytesIO()
            with patch.object(module.sys, "stdout", SimpleNamespace(buffer=output)):
                module.docker(os.sys.executable, "-c", f"print({secret!r})", show=True)
            self.assertNotIn(secret.encode(), output.getvalue())
            self.assertIn(b"redacted", output.getvalue())

    def test_foreign_resource_labels_cannot_be_adopted_with_a_stale_local_marker(self):
        for repo in self.states:
            module = self.load_dev(repo)
            marker = module.STATE / "docker-owned"
            marker.write_text(str(module.REPO))
            try:

                def fake_docker(*args, **kwargs):
                    return (
                        b"foreign-id\n" if "ls" in args else b"another-private-state\n"
                    )

                with (
                    patch.object(module, "docker", fake_docker),
                    self.assertRaises(RuntimeError),
                ):
                    module.claim()
            finally:
                marker.unlink()

    def test_readme_commands_reference_existing_executable_wrappers(self):
        import re

        for repo in self.clones:
            text = (WORKSPACE / repo / "README.md").read_text()
            for name in re.findall(r"\./scripts/docker/([a-z-]+\.sh)", text):
                paths = [
                    WORKSPACE / owner / "scripts/docker" / name for owner in self.clones
                ]
                matches = [path for path in paths if path.is_file()]
                self.assertTrue(matches, name)
                for path in matches:
                    self.assertTrue(os.access(path, os.X_OK), str(path))
                    subprocess.run(
                        ["sh", "-n", str(path)], check=True, capture_output=True
                    )

    def test_public_examples_contain_no_literal_credentials(self):
        import re

        examples = [SERVICE / ".env.example", SERVICE / "iam/.env.example"]
        if "paperless-ngx" in self.clones:
            examples += [
                WORKSPACE / "paperless-ngx/.env.example",
                WORKSPACE / "paperless-ngx/PaperlessAcl/.env.example",
            ]
        for path in examples:
            for line in path.read_text().splitlines():
                if not line or line.startswith("#") or "=" not in line:
                    continue
                name, value = line.split("=", 1)
                if re.search(r"(?:PASSWORD|SECRET|API_KEY|TOKEN|DBPASS)$", name):
                    self.assertTrue(
                        not value.strip("\"'"),
                        "Nonempty credential in public example: "
                        + path.name
                        + " / "
                        + name,
                    )
                if name == "ConnectionStrings__OcrDb":
                    self.assertTrue(
                        "Password=<OCR_DB_PASSWORD>" in value,
                        "Public OCR connection must use a placeholder",
                    )

    @unittest.skipUnless(
        (WORKSPACE / "paperless-ngx").is_dir(),
        "Optional integration requires Paperless source",
    )
    def test_ordinary_up_cannot_make_first_remote_selection(self):
        module = self.load_dev("paperless-ngx")
        with (
            patch.object(
                module,
                "config",
                return_value={"services": {"webserver": {}, "acl": {}}},
            ),
            patch.object(module, "claim"),
            patch.object(module, "docker", return_value=b"") as calls,
            patch.object(module.sys, "argv", ["deployment.py", "up"]),
            self.assertRaises(RuntimeError),
        ):
            module.main()
        self.assertFalse(any("up" in call.args for call in calls.call_args_list))

    def test_setup_preserves_private_env_and_is_idempotent(self):
        for repo, state in self.states.items():
            before = self.hashes(state)
            result = self.invoke(repo, "setup")
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(before, self.hashes(state))
            self.assertEqual(
                (self.clones[repo] / ".env").read_text(),
                "SENTINEL_PRIVATE_VALUE=never-copy-this-local-secret\n",
            )
            self.assertNotIn(
                "never-copy-this-local-secret",
                "".join(p.read_text() for p in state.rglob("*.env")),
            )

    def test_standalone_models_resolve_without_sibling_or_private_env(self):
        for repo in self.clones:
            self.assertFalse(
                (
                    self.clones[repo].parent
                    / ("paperless-ngx" if repo == "ocr-service" else "ocr-service")
                ).exists()
            )
            result = self.invoke(repo, "config")
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertNotIn("Password=", result.stdout + result.stderr)

    def test_missing_input_is_not_replaced(self):
        state = self.states["ocr-service"]
        path = state / "inputs/worker/broker-password"
        saved = path.read_bytes()
        held = state.parent / "held-test-password"
        path.rename(held)
        try:
            result = self.invoke("ocr-service", "setup")
            self.assertNotEqual(result.returncode, 0)
            self.assertFalse(path.exists())
            self.assertNotIn(saved.decode(), result.stderr + result.stdout)
        finally:
            held.rename(path)

    def test_new_credentials_are_distinct_and_not_printed(self):
        state = self.states["ocr-service"]
        a = (state / "inputs/acl/broker-password").read_text()
        b = (state / "inputs/worker/broker-password").read_text()
        self.assertNotEqual(a, b)
        self.assertEqual(len(a), 64)
        result = self.invoke("ocr-service", "setup")
        self.assertNotIn(a, result.stdout + result.stderr)
        self.assertNotIn(b, result.stdout + result.stderr)
        self.assertEqual((state / "iam.env").stat().st_mode & 0o777, 0o600)
        self.assertEqual(state.stat().st_mode & 0o777, 0o700)

    @unittest.skipUnless(
        (WORKSPACE / "paperless-ngx").is_dir(),
        "Optional integration requires both source repositories",
    )
    def test_optional_integration_connects_external_networks_without_replacing_infrastructure(
        self,
    ):
        clone = self.root / "integration siblings/paperless-ngx"
        shutil.copytree(self.clones["paperless-ngx"], clone)
        shutil.copytree(
            self.clones["ocr-service"] / "scripts/docker",
            clone.parent / "ocr-service/scripts/docker",
        )
        # Use the repository recorded by the selected state, independently of
        # the integration checkout's location.
        trust = (
            self.clones["ocr-service"]
            / "src/OcrService.Infrastructure/Trust/EventTrust.cs"
        )
        trust.parent.mkdir(parents=True)
        shutil.copy2(
            SERVICE / "src/OcrService.Infrastructure/Trust/EventTrust.cs", trust
        )
        shutil.copytree(
            WORKSPACE / "paperless-ngx/contracts/ocr", clone / "contracts/ocr"
        )
        state = self.root / "integration state"
        env = dict(
            os.environ, SD6_PAPERLESS_DEV_STATE=str(state), PYTHONDONTWRITEBYTECODE="1"
        )
        run = lambda action, *args: subprocess.run(
            [str(clone / "scripts/docker" / (action + ".sh")), *args],
            env=env,
            cwd="/tmp",
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(run("setup").returncode, 0)
        ocr_state = self.states["ocr-service"]
        (ocr_state / "build").mkdir(exist_ok=True)
        # No image was built. This pin is only a synthetic configuration fixture.
        manifest = b'{"synthetic_config_fixture":true}\n'
        (ocr_state / "build/multiformat-manifest.json").write_bytes(manifest)
        (ocr_state / "build/deployment-pins.env").write_text(
            "SD6_MULTIFORMAT_MANIFEST_SHA256="
            + hashlib.sha256(manifest).hexdigest()
            + "\n"
        )
        result = run("integrate", "--ocr-state", str(ocr_state))
        self.assertEqual(result.returncode, 0, result.stderr)
        before = self.hashes(state)
        self.assertEqual(run("integrate", "--ocr-state", str(ocr_state)).returncode, 0)
        self.assertEqual(before, self.hashes(state))
        result = run("config")
        self.assertEqual(result.returncode, 0, result.stderr)
        previous = os.environ.get("SD6_PAPERLESS_DEV_STATE")
        os.environ["SD6_PAPERLESS_DEV_STATE"] = str(state)
        try:
            spec = importlib.util.spec_from_file_location(
                "paperless_integration_check", clone / "scripts/docker/deployment.py"
            )
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
            model = json.loads(
                module.docker(*module.compose("config", "--format", "json"))
            )
        finally:
            if previous is None:
                os.environ.pop("SD6_PAPERLESS_DEV_STATE", None)
            else:
                os.environ["SD6_PAPERLESS_DEV_STATE"] = previous
        self.assertEqual(
            set(model["services"]),
            {"webserver", "db", "broker", "tika", "gotenberg", "acl"},
        )
        self.assertTrue(model["networks"]["ocr-g5"]["external"])
        self.assertEqual(model["networks"]["ocr-g5"]["name"], "ocr_g5")
        self.assertEqual(
            model["services"]["acl"]["build"]["context"], str(clone.parent)
        )
        self.assertEqual(
            model["services"]["webserver"]["environment"]["OCR_SERVICE_MICROSERVICE"],
            "true",
        )
        self.assertEqual(
            model["services"]["webserver"]["environment"][
                "PAPERLESS_OCR_SERVICE_PROFILE"
            ],
            "general-multiformat",
        )
        self.assertEqual(
            str(model["services"]["webserver"]["ports"][0]["published"]), "18000"
        )
        self.assertEqual(
            model["services"]["webserver"]["ports"][0]["host_ip"], "127.0.0.1"
        )
        self.assertEqual(
            model["services"]["webserver"]["environment"]["PAPERLESS_URL"],
            "http://localhost:18000",
        )
        self.assertFalse(model["services"]["acl"].get("ports"))
        acl = model["services"]["acl"]["environment"]
        django = model["services"]["webserver"]["environment"]
        if os.environ.get("SD6_OCR_TRUST_PROBE"):
            self.assert_acl_trust_runtime(model["services"]["acl"])
        for key, relative in {
            "Kestrel__Certificates__Default__Path": "inputs/acl/server.crt",
            "Kestrel__Certificates__Default__KeyPath": "inputs/acl/server.key",
            "Acl__G5__Runtime__BrokerPasswordFile": "inputs/acl/broker-password",
            "Acl__G5__Runtime__CertificateAuthorityFile": "inputs/public/ca.pem",
            "Acl__G5__Runtime__SigningKeyFile": "inputs/acl/event-signing.pem",
            "Acl__G5__Runtime__RegistryFile": "inputs/public/trust-registry.json",
            "Acl__G5__Runtime__ArtifactRoot": "artifacts",
        }.items():
            self.assertEqual(
                self.bound_path(model, "acl", acl[key]), ocr_state / relative
            )
        self.assertEqual(
            acl["Acl__G5__Runtime__CatalogRoot"], "/app/canonical-contracts"
        )
        self.assertTrue(
            "COPY paperless-ngx/contracts/ocr/ /app/canonical-contracts/"
            in (WORKSPACE / "paperless-ngx/PaperlessAcl/Dockerfile").read_text(),
            "ACL image does not provide its configured catalog",
        )
        connector = json.loads((ocr_state / "connector.json").read_text())
        secret_file = self.bound_path(
            model, "webserver", django["PAPERLESS_OCR_G5_SECRET_FILE"]
        )
        self.assertTrue(
            secret_file.read_text() == connector["django_client_secret"],
            "Generated connector credential does not match OCR IAM identity",
        )
        self.assertEqual(
            self.bound_path(model, "webserver", django["PAPERLESS_OCR_G5_CA_FILE"]),
            ocr_state / "inputs/public/ca.pem",
        )
        self.assertEqual(
            self.bound_path(
                model, "webserver", django["PAPERLESS_OCR_I7_ARTIFACT_ROOT"]
            ),
            ocr_state / "artifacts",
        )
        ocr_model = self.resolved_model("ocr-service")
        ocr_env = ocr_model["services"]["ocr-service"]["environment"]
        self.assertTrue(
            acl["Acl__G5__Runtime__RegistryDigest"] == ocr_env["Trust__RegistrySha256"],
            "ACL/OCR trust registry digests differ",
        )
        self.assertTrue(
            acl["Acl__G5__Runtime__MultiformatEngineDigest"]
            == ocr_env["Engine__MultiformatManifestSha256"],
            "ACL/OCR measured engine digests differ",
        )
        self.assertTrue(
            connector["django_client_secret"]
            == ocr_model["services"]["keycloak"]["environment"][
                "KEYCLOAK_DJANGO_CLIENT_SECRET"
            ],
            "Connector secret does not match realm import credential",
        )
        self.assertTrue(
            "ocr-env-export" not in json.dumps(model),
            "Historical state required for integration",
        )
        self.assertTrue(
            not any("/run/ocr-django" in str(value) for value in django.values()),
            "Generated connector depends on historical Django secret mounts",
        )
        # Referenced OCR state remains live bind input after integration preparation.
        # Later Paperless commands must reject drift before any Docker mutation.
        for relative in [
            "inputs/public/trust-registry.json",
            "build/multiformat-manifest.json",
            "build/deployment-pins.env",
        ]:
            with self.subTest(changed_ocr_input=relative):
                path = ocr_state / relative
                saved = path.read_bytes()
                try:
                    if relative.endswith("deployment-pins.env"):
                        path.write_text(
                            "SD6_MULTIFORMAT_MANIFEST_SHA256=" + "0" * 64 + "\n"
                        )
                    else:
                        path.write_bytes(saved + b"\n")
                    result = run("config")
                    self.assertNotEqual(
                        result.returncode, 0, "Changed OCR bind input was accepted"
                    )
                    self.assertNotIn("Password=", result.stdout + result.stderr)
                finally:
                    path.write_bytes(saved)

    def test_generated_tls_verifies_and_rejects_wrong_hostname(self):
        state = self.states["ocr-service"]
        for folder, hostname in [
            ("postgres", "ocr-db"),
            ("valkey", "g5-broker"),
            ("keycloak", "keycloak"),
            ("acl", "acl"),
            ("converters", "ocr-converters"),
        ]:
            args = [
                "openssl",
                "verify",
                "-CAfile",
                str(state / "inputs/public/ca.pem"),
                "-verify_hostname",
                hostname,
                str(state / "inputs" / folder / "server.crt"),
            ]
            self.assertEqual(
                subprocess.run(args, capture_output=True, check=False).returncode, 0
            )
            args[-2] = "wrong-host.invalid"
            self.assertNotEqual(
                subprocess.run(args, capture_output=True, check=False).returncode, 0
            )
            key = state / "inputs" / folder / "server.key"
            from_key = subprocess.run(
                ["openssl", "pkey", "-in", str(key), "-pubout", "-outform", "DER"],
                capture_output=True,
                check=True,
            ).stdout
            cert_public = subprocess.run(
                [
                    "openssl",
                    "x509",
                    "-in",
                    str(state / "inputs" / folder / "server.crt"),
                    "-pubkey",
                    "-noout",
                ],
                capture_output=True,
                check=True,
            ).stdout
            from_cert = subprocess.run(
                ["openssl", "pkey", "-pubin", "-outform", "DER"],
                input=cert_public,
                capture_output=True,
                check=True,
            ).stdout
            self.assertTrue(from_key == from_cert, "Generated certificate/key mismatch")

    def test_component_boundaries_and_local_security_configuration(self):
        # Import only our ordinary wrapper source; compose config never invokes the daemon.
        repo = "ocr-service"
        previous = os.environ.get("SD6_OCR_DEV_STATE")
        os.environ["SD6_OCR_DEV_STATE"] = str(self.states[repo])
        try:
            spec = importlib.util.spec_from_file_location(
                "ocr_dev_check", self.clones[repo] / "scripts/docker/deployment.py"
            )
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
            model = json.loads(
                module.docker(
                    *module.compose(
                        "--profile", "migration", "config", "--format", "json"
                    )
                )
            )
        finally:
            if previous is None:
                os.environ.pop("SD6_OCR_DEV_STATE", None)
            else:
                os.environ["SD6_OCR_DEV_STATE"] = previous
        self.assertNotIn("django", model["services"])
        self.assertNotIn("acl", model["services"])
        self.assertFalse(model["services"]["ocr-service"].get("ports"))
        env = model["services"]["ocr-service"]["environment"]
        self.assertEqual(env["Database__AllowUnencryptedIsolatedDatabase"], "false")
        self.assertEqual(env["Authentication__AllowInsecureIsolatedAuthority"], "false")
        self.assertIn("SSL Mode=VerifyFull", env["ConnectionStrings__OcrDb"])
        self.assertTrue(model["networks"]["g5"]["internal"])
        self.assertFalse(any(v.get("external") for v in model["volumes"].values()))
        self.assertNotIn("paperless-ngx", json.dumps(model))


if __name__ == "__main__":
    unittest.main(verbosity=2)
