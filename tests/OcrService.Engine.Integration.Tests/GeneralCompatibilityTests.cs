using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Infrastructure.Engines;

namespace OcrService.Engine.Integration.Tests;

public sealed class GeneralCompatibilityTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("sd6-general-compatibility-").FullName;

    [Theory]
    [InlineData(OcrMode.Auto, 2)]
    [InlineData(OcrMode.Auto, 6)]
    [InlineData(OcrMode.Redo, 2)]
    [InlineData(OcrMode.Redo, 6)]
    public async Task RecoverableEngineErrorsUseOneForceAttemptWithOriginalOptionSemantics(OcrMode mode, int exit)
    {
        var options = Options(firstExit: exit);
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(),
            new(Mode: mode, Clean: OcrClean.CleanFinal, Deskew: true), CancellationToken.None);
        Assert.Equal("recognized", result.Text);
        var calls = Calls();
        Assert.Equal(2, calls.Length);
        Assert.Contains("--force-ocr", calls[1]);
        Assert.DoesNotContain("--redo-ocr", calls[1]);
        Assert.DoesNotContain("--skip-text", calls[1]);
        Assert.Equal(mode != OcrMode.Redo, calls[1].Contains("--deskew"));
        Assert.Equal(mode != OcrMode.Redo, calls[1].Contains("--clean-final"));
        Assert.Equal(mode == OcrMode.Redo, calls[1].Contains("--clean"));
        AssertClean(options);
    }

    [Theory]
    [InlineData(OcrMode.Auto)]
    [InlineData(OcrMode.Redo)]
    [InlineData(OcrMode.Force)]
    public async Task EmptyTextGetsOneForceAttemptAndThenMayRemainValidEmpty(OcrMode mode)
    {
        var options = Options(recognized: "");
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(), new(Mode: mode), CancellationToken.None);
        Assert.Equal("", result.Text);
        Assert.NotNull(result.Archive);
        Assert.Equal(2, Calls().Length);
        Assert.Contains("--force-ocr", Calls()[1]);
        AssertClean(options);
    }

    [Theory]
    [InlineData(OcrMode.Auto)]
    [InlineData(OcrMode.Redo)]
    [InlineData(OcrMode.Force)]
    public async Task TextOnlyRequestDoesNotReturnAnArchive(OcrMode mode)
    {
        var options = Options();
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(),
            new(Mode: mode, ProduceArchive: false), CancellationToken.None);
        Assert.Equal("recognized", result.Text);
        Assert.Null(result.Archive);
        Assert.Single(Calls());
        AssertClean(options);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutoPreservesOriginalTextAfterEmptyForceRecovery(bool archive)
    {
        var original = new string('x', 51);
        var options = Options(original: original, recognized: "");
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(),
            new(Mode: OcrMode.Auto, ProduceArchive: archive), CancellationToken.None);
        Assert.Equal(original, result.Text);
        Assert.Equal(archive, result.Archive is not null);
        Assert.Equal(archive ? 2 : 0, Calls().Length);
        AssertClean(options);
    }

    [Theory]
    [InlineData(3, "OCR_ENGINE_UNAVAILABLE", true)]
    [InlineData(4, "OCR_INVALID_OUTPUT", false)]
    [InlineData(7, "OCR_ENGINE_FAILED", false)]
    public async Task OtherFailuresDoNotAcquireAnExtraForceAttempt(int exit, string code, bool retryable)
    {
        var options = Options(firstExit: exit);
        using var engine = new OcrMyPdfEngine(options, new(options));
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => engine.ProcessAsync(
            "%PDF-synthetic"u8.ToArray(), new(Mode: OcrMode.Auto), CancellationToken.None));
        Assert.Equal(code, error.SafeCode);
        Assert.Equal(retryable, error.Retryable);
        Assert.Single(Calls());
        AssertClean(options);
    }

    [Theory]
    [InlineData(OcrMode.Auto)]
    [InlineData(OcrMode.Redo)]
    [InlineData(OcrMode.Force)]
    public async Task IncompleteSidecarUsesWholePdfText(OcrMode mode)
    {
        var options = Options(recognized: "digital and scanned page text", sidecar: "[OCR skipped on page 1]");
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(), new(Mode: mode), CancellationToken.None);
        Assert.Equal("digital and scanned page text", result.Text);
        Assert.Single(Calls());
        AssertClean(options);
    }

    [Theory]
    [InlineData(OcrMode.Auto)]
    [InlineData(OcrMode.Force)]
    public async Task EmptySidecarUsesSearchablePdfBeforeForceRecovery(OcrMode mode)
    {
        var options = Options(original: new string('x', 51), recognized: "complete searchable text", sidecar: " \n\f ");
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(), new(Mode: mode), CancellationToken.None);
        Assert.Equal("complete searchable text", result.Text);
        Assert.NotNull(result.Archive);
        Assert.Single(Calls());
        AssertClean(options);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOutputTextExtractionCannotCompleteAsEmptyText(bool missingOutput)
    {
        var options = Options(sidecar: "[OCR skipped on page 1]");
        File.WriteAllText(options.PdfTextExecutable, $"#!{TestPythonExecutable}\nimport pathlib, sys\n" +
            "if pathlib.Path(sys.argv[-2]).name == 'input.pdf':\n" +
            "    pathlib.Path(sys.argv[-1]).write_text('')\n" +
            "    sys.exit(0)\n" +
            (missingOutput ? "sys.exit(0)\n" : "pathlib.Path(sys.argv[-1]).write_text('partial text')\nsys.exit(1)\n"));
        RepinTextTool(options);
        using var engine = new OcrMyPdfEngine(options, new(options));
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => engine.ProcessAsync(
            "%PDF-synthetic"u8.ToArray(), new(Mode: OcrMode.Auto), CancellationToken.None));
        Assert.Equal("OCR_INVALID_OUTPUT", error.SafeCode);
        Assert.Single(Calls());
        AssertClean(options);
    }

    [Fact]
    public async Task OffModeCannotCompleteWhenOriginalTextExtractionFails()
    {
        var options = Options();
        File.WriteAllText(options.PdfTextExecutable, $"#!{TestPythonExecutable}\nimport sys\nsys.exit(1)\n");
        RepinTextTool(options);
        using var engine = new OcrMyPdfEngine(options, new(options));
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => engine.ProcessAsync(
            "%PDF-synthetic"u8.ToArray(), new(Mode: OcrMode.Off, ProduceArchive: false), CancellationToken.None));
        Assert.Equal("OCR_INVALID_OUTPUT", error.SafeCode);
        Assert.Empty(Calls());
        AssertClean(options);
    }

    [Fact]
    public async Task FailedOriginalTextProbeStillAllowsSuccessfulOcr()
    {
        var options = Options();
        File.WriteAllText(options.PdfTextExecutable, $"#!{TestPythonExecutable}\nimport sys\nsys.exit(1)\n");
        RepinTextTool(options);
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(), new(Mode: OcrMode.Auto), CancellationToken.None);
        Assert.Equal("recognized", result.Text);
        Assert.Single(Calls());
        AssertClean(options);
    }

    [Theory]
    [InlineData(OcrMode.Auto, null)]
    [InlineData(OcrMode.Redo, null)]
    [InlineData(OcrMode.Force, 2)]
    public async Task MixedMultipageResultRetainsWholePdfTextAndPageSelection(OcrMode mode, int? selectedPages)
    {
        var options = Options(original: new string('x', 51), recognized: "digital page one scanned page two digital page three",
            sidecar: mode == OcrMode.Redo ? "new scan only" : "[OCR skipped on page(s) 1] new scan only", pageCount: 3);
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(),
            new(Mode: mode, Pages: selectedPages), CancellationToken.None);
        Assert.Equal("digital page one scanned page two digital page three", result.Text);
        Assert.NotNull(result.Archive);
        var call = Assert.Single(Calls());
        Assert.Equal(selectedPages is null, call.Contains("--sidecar"));
        if (selectedPages is not null) Assert.Equal("1-2", call[Array.IndexOf(call, "--pages") + 1]);
        AssertClean(options);
    }

    private static void RepinTextTool(EngineOptions options)
    {
        var manifest = JsonNode.Parse(File.ReadAllText(options.ManifestPath))!;
        manifest["tool_files"]!["poppler"]!["sha256"] = Digest(options.PdfTextExecutable);
        File.WriteAllText(options.ManifestPath, manifest.ToJsonString());
        options.ManifestSha256 = Digest(options.ManifestPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutoPreservesTaggedShortTextWithoutRunningOcr(bool indirect)
    {
        var options = Options(original: "short", tagged: true, indirect: indirect);
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(),
            new(Mode: OcrMode.Auto, ProduceArchive: false), CancellationToken.None);
        Assert.Equal("short", result.Text);
        Assert.Null(result.Archive);
        Assert.Empty(Calls());
        AssertClean(options);
    }

    [Fact]
    public async Task TaggedTextlessPdfStillRunsOcr()
    {
        var options = Options(tagged: true);
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(),
            new(Mode: OcrMode.Auto), CancellationToken.None);
        Assert.Equal("recognized", result.Text);
        Assert.Single(Calls());
        Assert.DoesNotContain("--skip-text", Calls()[0]);
    }

    [Fact]
    public async Task UnrelatedMarkedObjectDoesNotMakeShortTextBornDigital()
    {
        var options = Options(original: "short");
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(),
            new(Mode: OcrMode.Auto, ProduceArchive: false), CancellationToken.None);
        Assert.Equal("recognized", result.Text);
        Assert.Single(Calls());
    }

    [Theory]
    [InlineData("pdfa")]
    [InlineData("pdfa-1")]
    [InlineData("pdfa-2")]
    [InlineData("pdfa-3")]
    public async Task OffConversionNeverEnablesOcrOrForceRecovery(string outputType)
    {
        var options = Options(original: "original", recognized: "original");
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(),
            new(Mode: OcrMode.Off, OutputType: outputType, Deskew: true, Rotate: true,
                Clean: OcrClean.CleanFinal, Pages: 1), CancellationToken.None);
        Assert.Equal("original", result.Text);
        Assert.NotNull(result.Archive);
        var call = Assert.Single(Calls());
        Assert.Equal("none", call[Array.IndexOf(call, "--ocr-engine") + 1]);
        foreach (var flag in new[] { "--force-ocr", "--redo-ocr", "--deskew", "--rotate-pages", "--clean-final", "--pages" })
            Assert.DoesNotContain(flag, call);
    }

    [Theory]
    [InlineData(2, "OCR_INVALID_INPUT")]
    [InlineData(6, "OCR_UNSUPPORTED_PROFILE")]
    public async Task OffConversionFailureCannotStartForceOcr(int exit, string code)
    {
        var options = Options(firstExit: exit);
        using var engine = new OcrMyPdfEngine(options, new(options));
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => engine.ProcessAsync(
            "%PDF-synthetic"u8.ToArray(), new(Mode: OcrMode.Off, OutputType: "pdfa"), CancellationToken.None));
        Assert.Equal(code, error.SafeCode);
        Assert.Single(Calls());
    }

    [Theory]
    [InlineData("image-preparation/3", true)]
    [InlineData("image-preparation/2", false)]
    [InlineData("image-preparation/1", false)]
    public void ImageStartupBindsCurrentPreparationProtocol(string revision, bool accepted)
    {
        var options = Options();
        options.ImagePreparationEnabled = true;
        options.MaximumDecodedPixels = 1_000_000;
        options.PreparationExecutable = TestPythonExecutable;
        options.PreparationScript = Path.Combine(AppContext.BaseDirectory, "Engines/prepare_image.py");
        var manifest = JsonNode.Parse(File.ReadAllText(options.ManifestPath))!;
        manifest["input_preparation"] = JsonSerializer.SerializeToNode(new
        {
            revision, script_path = options.PreparationScript, script_sha256 = Digest(options.PreparationScript),
            executable_path = options.PreparationExecutable, executable_sha256 = Digest(options.PreparationExecutable),
            maximum_decoded_pixels = options.MaximumDecodedPixels, maximum_frames = options.MaximumPages
        });
        File.WriteAllText(options.ManifestPath, manifest.ToJsonString());
        options.ManifestSha256 = Digest(options.ManifestPath);
        Assert.Equal(accepted, OcrMyPdfEngine.ValidateConfiguration(options));
    }

    [Theory]
    [InlineData(OcrExecutionProfile.General, "svc-2/1", false)]
    [InlineData(OcrExecutionProfile.General, "svc-2/2", false)]
    [InlineData(OcrExecutionProfile.General, "svc-2/4", true)]
    [InlineData(OcrExecutionProfile.General, "svc-2/3", false)]
    [InlineData(OcrExecutionProfile.I7Synthetic, "svc-2/1", true)]
    public void GeneralStartupRequiresCurrentHostIdentity(OcrExecutionProfile profile, string revision, bool accepted)
    {
        var options = Options();
        options.Profile = profile;
        var manifest = JsonNode.Parse(File.ReadAllText(options.ManifestPath))!;
        manifest["host_revision"] = revision;
        File.WriteAllText(options.ManifestPath, manifest.ToJsonString());
        options.ManifestSha256 = Digest(options.ManifestPath);
        Assert.Equal(accepted, OcrMyPdfEngine.ValidateConfiguration(options));
    }

    [Theory]
    [InlineData(OcrMode.Force)]
    [InlineData(OcrMode.Redo)]
    public async Task EmptyRecoveryPreservesBornDigitalOriginalInOtherModes(OcrMode mode)
    {
        var original = new string('x', 51);
        var options = Options(original: original, recognized: "");
        using var engine = new OcrMyPdfEngine(options, new(options));
        var result = await engine.ProcessAsync("%PDF-synthetic"u8.ToArray(), new(Mode: mode), CancellationToken.None);
        Assert.Equal(original, result.Text);
        Assert.Equal(2, Calls().Length);
        AssertClean(options);
    }

    private static string TestPythonExecutable =>
        Environment.GetEnvironmentVariable("OCR_PREPARATION_TEST_PYTHON")
        ?? "/usr/bin/python3";

    private EngineOptions Options(int firstExit = 0, string original = "", string recognized = "recognized",
        string? sidecar = null, bool tagged = false, bool indirect = false, int pageCount = 1)
    {
        var calls = JsonSerializer.Serialize(Path.Combine(root, "calls.json"));
        var engine = Script("ocr", $"""
            import json, pathlib, sys
            path = pathlib.Path({calls})
            calls = json.loads(path.read_text()) if path.exists() else []
            calls.append(sys.argv[1:])
            path.write_text(json.dumps(calls))
            if len(calls) == 1 and {firstExit}:
                sys.exit({firstExit})
            pathlib.Path(sys.argv[-1]).write_bytes(b'%PDF-synthetic')
            if '--sidecar' in sys.argv:
                pathlib.Path(sys.argv[sys.argv.index('--sidecar') + 1]).write_text({JsonSerializer.Serialize(sidecar ?? recognized)})
            """);
        var objects = new JsonObject
        {
            ["trailer"] = new JsonObject { ["value"] = new JsonObject { ["/Root"] = "1 0 R" } },
            ["obj:1 0 R"] = new JsonObject { ["value"] = new JsonObject
            {
                ["/Type"] = "/Catalog",
                ["/MarkInfo"] = indirect ? JsonValue.Create("2 0 R") : new JsonObject { ["/Marked"] = tagged }
            } },
            ["obj:2 0 R"] = new JsonObject { ["value"] = new JsonObject { ["/Marked"] = tagged } },
            ["obj:3 0 R"] = new JsonObject { ["value"] = new JsonObject
            {
                ["/MarkInfo"] = new JsonObject { ["/Marked"] = true }
            } }
        };
        var pdfJson = new JsonObject
        {
            ["pages"] = new JsonArray(Enumerable.Range(0, pageCount).Select(_ => (JsonNode)new JsonObject()).ToArray()),
            ["encrypt"] = new JsonObject { ["encrypted"] = false },
            ["qpdf"] = new JsonArray(new JsonObject { ["jsonversion"] = 2 }, objects)
        }.ToJsonString();
        var validation = Script("qpdf", $"""
            import json, sys
            if sys.argv[1] == '--is-encrypted':
                sys.exit(2)
            if sys.argv[1] == '--json':
                print({JsonSerializer.Serialize(pdfJson)})
            if sys.argv[1] == '--show-npages':
                print('{pageCount}')
            """);
        var text = Script("text", $"""
            import pathlib, sys
            value = {JsonSerializer.Serialize(original)} if pathlib.Path(sys.argv[-2]).name == 'input.pdf' else {JsonSerializer.Serialize(recognized)}
            pathlib.Path(sys.argv[-1]).write_text(value)
            """);
        var options = new EngineOptions
        {
            Profile = OcrExecutionProfile.General, Executable = engine,
            PdfTextExecutable = text, PdfValidationExecutable = validation,
            TesseractExecutable = engine, GhostscriptExecutable = engine,
            ProcessSessionExecutable = "/usr/bin/setsid", LanguageDataPath = engine,
            ScratchRoot = Path.Combine(root, "scratch"), ContractsRoot = Path.Combine(AppContext.BaseDirectory, "contracts"),
            DeadlineSeconds = 10, MaximumConcurrency = 1, MaximumTextBytes = 2097152,
            MaximumPdfBytes = 20971520, MaximumCapturedCharacters = 2097152,
            ManifestPath = Path.Combine(root, "manifest.json")
        };
        var manifest = new JsonObject
        {
            ["host_revision"] = "svc-2/4",
            ["execution_config"] = JsonNode.Parse(JsonSerializer.Serialize(new
            {
                deadline_seconds = options.DeadlineSeconds, maximum_concurrency = options.MaximumConcurrency,
                maximum_text_bytes = options.MaximumTextBytes, maximum_pdf_bytes = options.MaximumPdfBytes,
                maximum_captured_characters = options.MaximumCapturedCharacters, jobs = 1, omp_thread_limit = 1
            })),
            ["execution_config_digest"] = options.ExecutionConfigurationDigest,
            ["language_data_path"] = engine, ["language_data_digest"] = Digest(engine)
        };
        var tools = new JsonObject();
        foreach (var (name, path) in new Dictionary<string, string>
        {
            ["ocrmypdf"] = engine, ["poppler"] = text, ["qpdf"] = validation,
            ["tesseract"] = engine, ["ghostscript"] = engine, ["setsid"] = options.ProcessSessionExecutable
        })
            tools[name] = new JsonObject { ["path"] = path, ["sha256"] = Digest(path) };
        manifest["tool_files"] = tools;
        File.WriteAllText(options.ManifestPath, manifest.ToJsonString());
        options.ManifestSha256 = Digest(options.ManifestPath);
        return options;
    }

    private string Script(string name, string body)
    {
        var path = Path.Combine(root, name);
        File.WriteAllText(path, $"#!{TestPythonExecutable}\n" + body + "\n");
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private string[][] Calls() => File.Exists(Path.Combine(root, "calls.json"))
        ? JsonSerializer.Deserialize<string[][]>(File.ReadAllText(Path.Combine(root, "calls.json")))! : [];
    private static string Digest(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private static void AssertClean(EngineOptions options) =>
        Assert.True(!Directory.Exists(options.ScratchRoot) || !Directory.EnumerateFileSystemEntries(options.ScratchRoot).Any());
    public void Dispose() => Directory.Delete(root, true);
}
