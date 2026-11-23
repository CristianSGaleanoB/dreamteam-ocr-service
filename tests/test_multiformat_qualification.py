import hashlib
import importlib.util
import io
import json
import os
import shlex
import shutil
import subprocess
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch
from zipfile import ZipFile

MODULE = (
    Path(__file__).parent
    / "OcrService.Engine.Integration.Tests/run-multiformat-qualification.py"
)
spec = importlib.util.spec_from_file_location("multiformat_qualification", MODULE)
qualification = importlib.util.module_from_spec(spec)
spec.loader.exec_module(qualification)


class QualificationSafetyTests(unittest.TestCase):
    def test_real_contract_distribution_reaches_the_test_compilation_stage(self):
        service = MODULE.parents[2]
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            context, stage = root / "context", root / "stage"
            qualification.copy_context(service, context)
            dockerfile = (context / "Dockerfile.qualification").read_text()
            copies = dockerfile.split(
                "FROM build AS qualification-test-build\n", 1
            )[1].split("RUN dotnet build", 1)[0]
            shutil.copytree(context / "contracts/runtime", stage / "contracts/runtime")
            for line in copies.splitlines():
                if line.startswith("COPY "):
                    _, source, target = shlex.split(line)
                    source, target = context / source, stage / target
                    if source.is_dir():
                        shutil.copytree(source, target, dirs_exist_ok=True)
                    else:
                        target.parent.mkdir(parents=True, exist_ok=True)
                        shutil.copy2(source, target)
            contracts = stage / "contracts"
            manifest = contracts / "manifest.sha256"
            self.assertTrue(manifest.is_file(), "Test build stage lost the real manifest")
            self.assertEqual(
                (service / "contracts/manifest.sha256").read_bytes(),
                manifest.read_bytes(),
            )
            for line in manifest.read_text().splitlines():
                digest, relative = line.split("  ", 1)
                with self.subTest(resource=relative):
                    self.assertEqual(
                        digest,
                        hashlib.sha256((contracts / relative).read_bytes()).hexdigest(),
                    )
            for name in ("engine-requirements.txt", "multiformat-requirements.txt"):
                self.assertEqual(
                    (service / "contracts" / name).read_bytes(),
                    (contracts / name).read_bytes(),
                )

    def run_office_script(self, root, *, exit_code=0, produce=True):
        binaries = root / "bin"
        binaries.mkdir()
        private = root / "private"
        fixtures = root / "fixtures"
        (fixtures / "office-sources").mkdir(parents=True)
        (fixtures / "office-sources/fontconfig.fodt").write_text("synthetic unit input")
        programs = {
            "fc-cache": '#!/bin/sh\nmkdir -p "$XDG_CACHE_HOME/fontconfig"\ntouch "$XDG_CACHE_HOME/fontconfig/unit.cache-8"\n',
            "fc-match": "#!/bin/sh\nprintf 'unit font\\n'\n",
            "soffice.bin": "#!/bin/sh\nprintf 'RAW_BINARY_MUST_NOT_RUN\\n'\nexit 81\n",
            "libreoffice": "#!/bin/sh\ncase \"$*\" in *--version*) printf 'LibreOffice unit version\\n'; exit 0;; esac\nprintf 'OFFICIAL_WRAPPER_SELECTED\\n'\n"
            + (
                "printf 'synthetic unit artifact' > "
                + str(fixtures / "fontconfig.docx")
                + "\n"
                if produce
                else ""
            )
            + "exit "
            + str(exit_code)
            + "\n",
        }
        for name, content in programs.items():
            path = binaries / name
            path.write_text(content)
            path.chmod(0o700)
        options = qualification.office_container_options("1234:2345")
        environment = dict(os.environ)
        for index, value in enumerate(options):
            if value == "--env":
                key, path = options[index + 1].split("=", 1)
                environment[key] = path.replace("/tmp/sd6-office", str(private))
        environment["PATH"] = str(binaries) + os.pathsep + os.environ["PATH"]
        environment["LIBREOFFICE_BIN_PATH"] = str(binaries / "soffice.bin")
        script = qualification.office_script(
            [
                {
                    "source": "fontconfig.fodt",
                    "extension": ".docx",
                    "export": "docx:Office Open XML Text",
                }
            ]
        )
        script = script.replace("/tmp/sd6-office", str(private)).replace(
            "/fixtures", str(fixtures)
        )
        result = subprocess.run(
            ["/bin/sh"],
            input=script,
            env=environment,
            capture_output=True,
            text=True,
            timeout=10,
        )
        (root / "office-fixtures.log").write_text(result.stdout + result.stderr)
        return result

    def test_office_cli_uses_the_vendor_wrapper_instead_of_the_internal_restart_binary(
        self,
    ):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            result = self.run_office_script(root)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            self.assertIn("OFFICIAL_WRAPPER_SELECTED", result.stdout)
            self.assertNotIn("RAW_BINARY_MUST_NOT_RUN", result.stdout)
            self.assertTrue((root / "fixtures/document.docx").is_file())

    def test_office_nonzero_exit_is_not_ignored_even_if_output_exists(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            result = self.run_office_script(root, exit_code=81)
            self.assertEqual(81, result.returncode)
            details = qualification.office_diagnostics(root / "office-fixtures.log")
            self.assertEqual("convert-.docx", details["failed_command"]["step"])
            self.assertEqual(81, details["failed_command"]["exit_code"])
            self.assertFalse((root / "fixtures/document.docx").exists())

    def test_office_zero_exit_requires_the_expected_converted_artifact(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            result = self.run_office_script(root, produce=False)
            self.assertNotEqual(0, result.returncode)
            details = qualification.office_diagnostics(root / "office-fixtures.log")
            self.assertEqual(
                "require-converted-.docx", details["failed_command"]["step"]
            )
            self.assertIn(
                str(root / "fixtures/fontconfig.docx"), details["missing_artifacts"]
            )

    def test_office_uses_private_writable_paths_for_the_selected_user(self):
        options = qualification.office_container_options("1234:2345")
        values = [
            options[index + 1] for index, item in enumerate(options) if item == "--env"
        ]
        environment = dict(value.split("=", 1) for value in values)
        self.assertEqual("1234:2345", options[options.index("--user") + 1])
        self.assertEqual("/tmp/sd6-office/home", environment["HOME"])
        for key in (
            "XDG_CACHE_HOME",
            "XDG_CONFIG_HOME",
            "XDG_DATA_HOME",
            "XDG_RUNTIME_DIR",
            "TMPDIR",
        ):
            self.assertTrue(environment[key].startswith("/tmp/sd6-office/"))
        temporary = options[options.index("--tmpfs") + 1]
        self.assertIn("nosuid", temporary)
        self.assertIn("nodev", temporary)
        self.assertIn("noexec", temporary)
        script = qualification.office_script([])
        self.assertIn("umask 077", script)
        self.assertIn("fc-cache -f", script)
        self.assertIn('"$XDG_CACHE_HOME/fontconfig"', script)
        self.assertIn("test -w", script)

    def test_failed_docker_start_retains_the_actual_container_exit_and_log(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)

            def command(*arguments, **kwargs):
                if arguments[0] == "start":
                    kwargs["log"].write(
                        "Fontconfig error: No writable cache directories\n"
                    )
                    return subprocess.CompletedProcess(arguments, 1)
                self.assertEqual("inspect", arguments[0])
                return subprocess.CompletedProcess(
                    arguments,
                    0,
                    json.dumps(
                        {
                            "Status": "exited",
                            "ExitCode": 77,
                            "Error": "",
                            "OOMKilled": False,
                            "Running": False,
                        }
                    ),
                )

            with patch.object(qualification, "docker", side_effect=command):
                with self.assertRaises(RuntimeError) as caught:
                    qualification.start_container("owned-test", "office-fixtures", root)
            self.assertIn("docker_start_exit=1", str(caught.exception))
            self.assertIn("container_exit=77", str(caught.exception))
            self.assertIn("Fontconfig", str(caught.exception))
            evidence = json.loads((root / "office-fixtures-state.json").read_text())
            self.assertEqual(77, evidence["container_exit_code"])

    def test_failed_state_inspection_does_not_invent_a_container_exit_code(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            with patch.object(
                qualification,
                "docker",
                return_value=subprocess.CompletedProcess([], 1, "unavailable"),
            ):
                with self.assertRaises(RuntimeError) as caught:
                    qualification.start_container("owned-test", "office-fixtures", root)
            self.assertIn("container_exit=unknown", str(caught.exception))

    def test_office_failure_attaches_command_and_missing_artifact_to_the_stage(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)

            def command(*arguments, **kwargs):
                if arguments[0] == "start":
                    kwargs["log"].write(
                        "OFFICE_COMMAND_BEGIN\tconvert-.docx\t </usr/bin/libreoffice> <--headless>\n"
                        "OFFICE_COMMAND_END\tconvert-.docx\t81\nOFFICE_ARTIFACT\t/fixtures/fontconfig.docx\tfalse\t0\n"
                    )
                    return subprocess.CompletedProcess(arguments, 81)
                return subprocess.CompletedProcess(
                    arguments,
                    0,
                    json.dumps(
                        {
                            "Status": "exited",
                            "ExitCode": 81,
                            "Error": "",
                            "OOMKilled": False,
                            "Running": False,
                        }
                    ),
                )

            with patch.object(qualification, "docker", side_effect=command):
                with self.assertRaises(qualification.ContainerStageError) as caught:
                    qualification.start_container("owned", "office-fixtures", root)
            self.assertEqual(
                81, caught.exception.details["failed_command"]["exit_code"]
            )
            self.assertEqual(
                ["/fixtures/fontconfig.docx"],
                caught.exception.details["missing_artifacts"],
            )
            self.assertIn("/usr/bin/libreoffice", str(caught.exception))

    def test_office_smoke_requires_a_readable_artifact_and_preserved_text(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / "fixtures").mkdir()
            (root / "office-fixtures.log").write_text("FONTCONFIG_CACHE_WRITTEN\n")
            with ZipFile(root / "fixtures/document.docx", "w") as document:
                document.writestr(
                    "word/document.xml",
                    "<document><text>SD6 Fontconfig regression 12345</text></document>",
                )
            self.assertTrue(qualification.verify_office_smoke(root)["text_preserved"])
            with ZipFile(root / "fixtures/document.docx", "w") as document:
                document.writestr("word/document.xml", "<document/>")
            with self.assertRaisesRegex(RuntimeError, "lost the synthetic source text"):
                qualification.verify_office_smoke(root)

    def test_office_smoke_rejects_fontconfig_errors_even_when_an_artifact_exists(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / "fixtures").mkdir()
            (root / "office-fixtures.log").write_text(
                "FONTCONFIG_CACHE_WRITTEN\nFontconfig error: No writable cache directories\n"
            )
            with ZipFile(root / "fixtures/document.docx", "w") as document:
                document.writestr(
                    "word/document.xml",
                    "<document><text>SD6 Fontconfig regression 12345</text></document>",
                )
            with self.assertRaisesRegex(RuntimeError, "writable Fontconfig cache"):
                qualification.verify_office_smoke(root)

    def test_preflight_failure_never_creates_or_removes_resources(self):
        with (
            patch.object(qualification, "baseline", return_value={}),
            patch.object(
                qualification, "image", side_effect=RuntimeError("Docker access denied")
            ),
            patch.object(qualification, "docker") as docker,
            redirect_stdout(io.StringIO()) as output,
        ):
            code = qualification.run(
                SimpleNamespace(
                    run=False,
                    tika_image="tika:version",
                    gotenberg_image="gotenberg:version",
                )
            )
        self.assertEqual(1, code)
        docker.assert_not_called()
        summary = json.loads(output.getvalue().split("\n", 1)[1])
        self.assertFalse(summary["all_formats_passed"])
        self.assertEqual(25, len(summary["formats"]))
        self.assertTrue(
            all(
                item["status"] == "NOT EXECUTED" for item in summary["formats"].values()
            )
        )

    def test_preexisting_runtime_drift_cannot_return_success(self):
        before = {"existing": ["started", "true", "0"]}
        after = {"existing": ["changed", "true", "1"]}
        with (
            patch.object(qualification, "baseline", side_effect=[before, after]),
            patch.object(
                qualification, "image", return_value={"image_id": "synthetic"}
            ),
            redirect_stdout(io.StringIO()),
        ):
            code = qualification.run(
                SimpleNamespace(
                    run=False,
                    tika_image="tika:version",
                    gotenberg_image="gotenberg:version",
                )
            )
        self.assertEqual(1, code)

    def test_unowned_resource_never_passes_cleanup_authority_check(self):
        with patch.object(
            qualification,
            "docker",
            return_value=SimpleNamespace(returncode=0, stdout="someone-else\n"),
        ):
            self.assertFalse(qualification.owned("container", "existing", "this-run"))
            self.assertFalse(qualification.owned("network", "existing", "this-run"))

    def test_format_success_does_not_hide_regression_failure_or_missing_cases(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "results.trx"
            rows = "".join(
                "<UnitTestResult testName='ActualIndependentProcessingPreservesEachSyntheticFormat(extension: \"."
                + extension
                + '")\' outcome="Passed" />'
                for extension in qualification.EXTENSIONS
            )
            for total, passed, expected in (
                (97, 97, True),
                (97, 96, False),
                (25, 25, False),
            ):
                with self.subTest(total=total, passed=passed):
                    path.write_text(
                        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>'
                        + rows
                        + '</Results><ResultSummary><Counters total="'
                        + str(total)
                        + '" passed="'
                        + str(passed)
                        + '" /></ResultSummary></TestRun>'
                    )
                    result = qualification.results(path)
                    self.assertTrue(result["all_formats_passed"])
                    self.assertEqual(expected, result["all_tests_passed"])

    def test_relay_rejects_unknown_route_and_transfer_encoding_before_connecting(self):
        relay_path = MODULE.parent / "Fixtures/qualification_relay.py"
        relay_spec = importlib.util.spec_from_file_location(
            "qualification_relay", relay_path
        )
        module = importlib.util.module_from_spec(relay_spec)
        relay_spec.loader.exec_module(module)
        for path, headers, expected in (
            ("/tika/../../private", {}, 404),
            (
                "/tika/rmeta/text",
                {"Content-Length": "1", "Transfer-Encoding": "chunked"},
                413,
            ),
        ):
            with self.subTest(path=path):
                handler = module.Relay.__new__(module.Relay)
                handler.command, handler.path, handler.headers = "PUT", path, headers
                with (
                    patch.object(handler, "send_error") as error,
                    patch.object(module.http.client, "HTTPConnection") as connection,
                ):
                    handler.forward()
                error.assert_called_once_with(expected)
                connection.assert_not_called()


if __name__ == "__main__":
    unittest.main()
