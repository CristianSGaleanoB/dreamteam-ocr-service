using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Application.Jobs;
using OcrService.Infrastructure.Artifacts;
using PaperlessAcl.Contracts;

namespace OcrService.Engine.Integration.Tests;

[SupportedOSPlatform("linux")]
public sealed class OcrJobProcessingTests(OcrTestEnvironment environment) : IClassFixture<OcrTestEnvironment>
{
    [Theory]
    [InlineData("recognition.pdf", false)]
    [InlineData("blank.pdf", true)]
    public async Task Real_engine_and_I4_artifacts_prepare_a_correlated_Ocr_outcome(string filename, bool empty)
    {
        var test = await Prepare(filename);
        var outcome = await new OcrJobProcessor(test.Contracts, test.Store, environment.Processor(test.Options))
            .ProcessAsync(test.Request, Guid.NewGuid(), "svc-processing", "svc-producer");
        using var request = JsonDocument.Parse(test.Request);
        Assert.Equal("new", test.Contracts.ValidateOutcome(test.Request, outcome, 1,
            request.RootElement.GetProperty("checksum").GetProperty("digest").GetString()!));
        using var document = JsonDocument.Parse(outcome);
        var payload = document.RootElement.GetProperty("payload");
        Assert.Equal("OcrCompleted", document.RootElement.GetProperty("event_type").GetString());
        Assert.Equal("ocr", payload.GetProperty("processor_kind").GetString());
        var text = await ReadOutput(test, payload.GetProperty("text").GetProperty("artifact"));
        var archive = await ReadOutput(test, payload.GetProperty("archive").GetProperty("artifact"));
        var recognized = new UTF8Encoding(false, true).GetString(text);
        var pdfText = await environment.ArchiveTextAsync(filename, archive);
        if (empty)
        {
            Assert.Equal("", recognized);
            Assert.Equal("", pdfText);
        }
        else
        {
            Assert.Contains("SD6 OCR COMPATIBILITY", recognized);
            Assert.Contains("Synthetic test document.", recognized);
            Assert.Contains("12345", pdfText);
        }
        Assert.True(archive.AsSpan().StartsWith("%PDF-"u8));
        foreach (var holder in new[] { "svc-processing", "svc-producer" })
        {
            using var hold = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(test.Root,
                "ocr-control", test.RequestId.ToString(), "holds", holder + ".json")));
            Assert.False(hold.RootElement.GetProperty("released").GetBoolean());
        }
        environment.ExportResult(filename, new OcrResult(recognized, archive), pdfText);
        environment.AssertClean();
    }

    [Fact]
    public async Task General_engine_processes_digital_pdf_through_existing_Ocr_job_and_artifact_path()
    {
        // The synthetic profile rejects this fixture; General must not inherit that engine restriction.
        var test = await Prepare("digital.pdf");
        test.Options.Profile = OcrExecutionProfile.General;
        using var manifestDocument = JsonDocument.Parse(
            await File.ReadAllTextAsync(test.Options.ManifestPath));

        var manifest = manifestDocument.RootElement;

        Console.WriteLine(
            $"Manifest SHA matches: " +
            $"{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                await File.ReadAllBytesAsync(test.Options.ManifestPath))) == test.Options.ManifestSha256}");

        Console.WriteLine(
            $"Execution digest matches: " +
            $"{manifest.GetProperty("execution_config_digest").GetString() == test.Options.ExecutionConfigurationDigest}");

        foreach (var tool in new[]
        {
            ("ocrmypdf", test.Options.Executable),
            ("poppler", test.Options.PdfTextExecutable),
            ("qpdf", test.Options.PdfValidationExecutable),
            ("tesseract", test.Options.TesseractExecutable),
            ("ghostscript", test.Options.GhostscriptExecutable),
            ("setsid", test.Options.ProcessSessionExecutable)
        })
        {
            var expected = manifest.GetProperty("tool_files").GetProperty(tool.Item1);
            var expectedPath = expected.GetProperty("path").GetString();
            var expectedHash = expected.GetProperty("sha256").GetString();

            var actualHash = File.Exists(tool.Item2)
                ? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    await File.ReadAllBytesAsync(tool.Item2)))
                : "MISSING";

            Console.WriteLine(
                $"{tool.Item1}: pathMatch={expectedPath == tool.Item2}, " +
                $"hashMatch={expectedHash == actualHash}");
        }
        var processor = new OcrProcessor(
            new OcrService.Infrastructure.Engines.OcrMyPdfEngine(test.Options,
                new OcrService.Infrastructure.Engines.EngineProcessRunner(test.Options)),
            OcrService.Infrastructure.Contracts.CanonicalCatalog.LoadEventContracts(environment.ContractsRoot),
            test.Options);
        var outcome = await new OcrJobProcessor(test.Contracts, test.Store, processor)
            .ProcessAsync(test.Request, Guid.NewGuid(), "svc-processing", "svc-producer");
        using var document = JsonDocument.Parse(outcome);

        Console.WriteLine("=== GENERAL OCR OUTCOME ===");
        Console.WriteLine(JsonSerializer.Serialize(
            document.RootElement,
            new JsonSerializerOptions { WriteIndented = true }));

        Assert.Equal(
            "OcrCompleted",
            document.RootElement.GetProperty("event_type").GetString());
        var payload = document.RootElement.GetProperty("payload");
        var archive = await ReadOutput(test, payload.GetProperty("archive").GetProperty("artifact"));
        Assert.True(archive.AsSpan().StartsWith("%PDF-"u8));
        _ = await ReadOutput(test, payload.GetProperty("text").GetProperty("artifact"));
        environment.AssertClean();
    }

    [Fact]
    public async Task Physically_ineligible_input_returns_existing_engine_failure_without_outputs()
    {
        var test = await Prepare("digital.pdf");
        using var outcome = JsonDocument.Parse(await new OcrJobProcessor(test.Contracts, test.Store, environment.Processor(test.Options))
            .ProcessAsync(test.Request, Guid.NewGuid(), "svc-processing", "svc-producer"));
        Assert.Equal("OcrFailed", outcome.RootElement.GetProperty("event_type").GetString());
        Assert.Equal("OCR_UNSUPPORTED_PROFILE", outcome.RootElement.GetProperty("payload").GetProperty("safe_code").GetString());
        Assert.False(Directory.Exists(Path.Combine(test.Root, "ocr", test.RequestId.ToString(), "working_archive")));
        environment.AssertClean();
    }

    [Fact]
    public async Task Missing_live_hold_cannot_execute_the_real_engine()
    {
        var test = await Prepare("recognition.pdf");
        await test.Store.ReleaseHoldAsync(test.RequestId, "svc-processing", CancellationToken.None);
        var error = await Assert.ThrowsAsync<ArtifactException>(() =>
            new OcrJobProcessor(test.Contracts, test.Store, environment.Processor(test.Options))
                .ProcessAsync(test.Request, Guid.NewGuid(), "svc-processing", "svc-producer"));
        Assert.Equal("HOLD_REQUIRED", error.Code);
        Assert.False(Directory.Exists(Path.Combine(test.Root, "ocr", test.RequestId.ToString(), "working_archive")));
        environment.AssertClean();
    }

    private async Task<Case> Prepare(string filename)
    {
        var options = environment.Options();
        var contracts = new OcrEventContracts(Path.Combine(environment.ContractsRoot, "catalog"), options.ManifestSha256);
        using var vectors = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(environment.ContractsRoot, "catalog", "vectors", "g5.v2.json")));
        var request = JsonNode.Parse(vectors.RootElement.GetProperty("cases").EnumerateArray()
            .Single(c => c.GetProperty("id").GetString() == "valid-request").GetProperty("raw").GetString()!)!.AsObject();
        var requestId = Guid.NewGuid();
        request["request_id"] = requestId.ToString();
        request["snapshot"]!["engine_manifest"]!["digest"] = options.ManifestSha256;
        request["options_digest"] = contracts.ReadSnapshot(request["snapshot"]!.ToJsonString()).OptionsDigest;
        var input = environment.Input(filename);
        var digest = OcrTestEnvironment.Digest(input);
        request["checksum"]!["digest"] = digest;
        request["payload"]!["input"]!["digest"] = digest;
        request["payload"]!["input"]!["byte_length"] = input.Length;
        request["payload"]!["deadline_seconds"] = options.DeadlineSeconds;
        var root = Path.Combine(environment.Root, "artifacts");
        Directory.CreateDirectory(Path.Combine(root, "ocr-control", requestId.ToString(), "holds"));
        var inputDirectory = Path.Combine(root, "ocr", requestId.ToString(), "processing_input");
        Directory.CreateDirectory(inputDirectory);
        var path = Path.Combine(inputDirectory, request["payload"]!["input"]!["artifact_id"]!.GetValue<string>());
        await File.WriteAllBytesAsync(path, input);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        var store = new FileSystemArtifactStore(new ArtifactStorageOptions { Enabled = true, Root = root }, contracts);
        await store.AcquireHoldAsync(requestId, "svc-processing", ArtifactHoldRole.ServiceProcessing, CancellationToken.None);
        await store.AcquireHoldAsync(requestId, "svc-producer", ArtifactHoldRole.ServiceProducer, CancellationToken.None);
        return new(contracts, store, options, contracts.Read(request.ToJsonString()), requestId, root);
    }

    private static async Task<byte[]> ReadOutput(Case test, JsonElement artifact)
    {
        var path = Path.Combine(test.Root, "ocr", test.RequestId.ToString(), artifact.GetProperty("role").GetString()!,
            artifact.GetProperty("artifact_id").GetString()!);
        var content = await File.ReadAllBytesAsync(path);
        test.Contracts.VerifyArtifact(artifact, content);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.GroupRead, File.GetUnixFileMode(path));
        return content;
    }

    private sealed record Case(OcrEventContracts Contracts, FileSystemArtifactStore Store, EngineOptions Options,
        string Request, Guid RequestId, string Root);
}
