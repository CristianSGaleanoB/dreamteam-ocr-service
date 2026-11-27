using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.Versioning;
using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Application.Jobs;
using OcrService.Infrastructure.Artifacts;
using OcrService.Infrastructure.Engines;
using PaperlessAcl.Contracts;

namespace OcrService.Engine.Integration.Tests;

[SupportedOSPlatform("linux")]
public sealed class JpegRecognitionTests(OcrTestEnvironment environment) : IClassFixture<OcrTestEnvironment>
{
    private EngineOptions Options()
    {
        var options = environment.Options();
        options.Profile = OcrExecutionProfile.General;
        options.ImagePreparationEnabled = true;
        options.PreparationExecutable = "/opt/ocr/bin/python";
        options.PreparationScript = Path.Combine(AppContext.BaseDirectory, "Engines/prepare_image.py");
        options.MaximumDecodedPixels = 25_000_000;
        options.SyntheticInputSha256s = [];
        environment.PinManifest(options);
        var manifest = JsonNode.Parse(File.ReadAllText(options.ManifestPath))!;
        manifest["input_preparation"] = JsonSerializer.SerializeToNode(new
        {
            revision = "image-preparation/3", script_path = options.PreparationScript,
            script_sha256 = OcrTestEnvironment.Digest(File.ReadAllBytes(options.PreparationScript)),
            executable_path = options.PreparationExecutable,
            executable_sha256 = OcrTestEnvironment.Digest(File.ReadAllBytes(options.PreparationExecutable)),
            maximum_decoded_pixels = options.MaximumDecodedPixels, maximum_frames = options.MaximumPages
        });
        File.WriteAllText(options.ManifestPath, manifest.ToJsonString());
        options.ManifestSha256 = OcrTestEnvironment.Digest(File.ReadAllBytes(options.ManifestPath));
        return options;
    }

    [Theory]
    [InlineData(OcrMode.Force, true)]
    [InlineData(OcrMode.Force, false)]
    [InlineData(OcrMode.Auto, true)]
    [InlineData(OcrMode.Redo, true)]
    [InlineData(OcrMode.Off, true)]
    [InlineData(OcrMode.Off, false)]
    public async Task JpegTraversesOcrArtifactsAndActualEngineWithOriginalIdentity(OcrMode mode, bool archiveIntent)
    {
        var options = Options();
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(environment.ContractsRoot, "catalog/vectors/g5.v4.json")));
        var input = Convert.FromBase64String(vector.RootElement.GetProperty("input_content_base64").GetString()!);
        var originalDigest = SHA256.HashData(input);
        var contracts = new OcrEventContracts(Path.Combine(environment.ContractsRoot, "catalog"), options.ManifestSha256);
        var request = JsonNode.Parse(vector.RootElement.GetProperty("request").GetRawText())!;
        var requestId = Guid.NewGuid();
        request["request_id"] = requestId.ToString();
        request["snapshot"]!["engine_manifest"]!["digest"] = options.ManifestSha256;
        request["snapshot"]!["effective_options"] = JsonSerializer.SerializeToNode(new
        {
            mode = mode.ToString().ToLowerInvariant(), languages = new[] { "eng" }, output_type = "pdf",
            pages = (int?)null, clean = "none", deskew = false, rotate = false, rotate_threshold = 12,
            image_dpi = (int?)null, max_image_pixels = (double?)null, color_conversion_strategy = "RGB", user_args = (string?)null
        });
        request["snapshot"]!["required_outputs"]!["archive_intent"] = archiveIntent;
        request["options_digest"] = contracts.ReadSnapshot(request["snapshot"]!.ToJsonString()).OptionsDigest;
        var artifactRoot = Path.Combine(environment.Root, requestId.ToString());
        Directory.CreateDirectory(Path.Combine(artifactRoot, "ocr-control", requestId.ToString(), "holds"));
        var folder = Path.Combine(artifactRoot, "ocr", requestId.ToString(), "processing_input");
        Directory.CreateDirectory(folder);
        var inputPath = Path.Combine(folder, request["payload"]!["input"]!["artifact_id"]!.GetValue<string>());
        await File.WriteAllBytesAsync(inputPath, input);
        File.SetUnixFileMode(inputPath, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        var artifacts = new FileSystemArtifactStore(new ArtifactStorageOptions { Enabled = true, Root = artifactRoot }, contracts, options);
        await artifacts.AcquireHoldAsync(requestId, "processing", ArtifactHoldRole.ServiceProcessing, CancellationToken.None);
        await artifacts.AcquireHoldAsync(requestId, "producer", ArtifactHoldRole.ServiceProducer, CancellationToken.None);
        using var engine = new OcrMyPdfEngine(options, new EngineProcessRunner(options));
        Assert.Contains("image/jpeg", engine.SupportedMediaTypes);
        var processor = new OcrProcessor(engine, new EventContracts(Path.Combine(environment.ContractsRoot, "catalog")), options);
        var raw = await new OcrJobProcessor(contracts, artifacts, processor, options).ProcessAsync(
            request.ToJsonString(), Guid.NewGuid(), "processing", "producer");
        Assert.Equal("new", contracts.ValidateOutcome(request.ToJsonString(), raw, 1, OcrTestEnvironment.Digest(input)));
        using var outcome = JsonDocument.Parse(raw);
        Assert.Equal("OcrCompleted", outcome.RootElement.GetProperty("event_type").GetString());
        var payload = outcome.RootElement.GetProperty("payload");
        var textDescriptor = payload.GetProperty("text").GetProperty("artifact");
        var text = await File.ReadAllTextAsync(Path.Combine(artifactRoot, "ocr", requestId.ToString(), "text", textDescriptor.GetProperty("artifact_id").GetString()!));
        if (mode == OcrMode.Off) Assert.Equal("", text);
        else Assert.Contains("Invoice 12345", text);
        Assert.Equal(archiveIntent, payload.GetProperty("archive").GetProperty("present").GetBoolean());
        if (archiveIntent)
        {
            var descriptor = payload.GetProperty("archive").GetProperty("artifact");
            var pdf = await File.ReadAllBytesAsync(Path.Combine(artifactRoot, "ocr", requestId.ToString(), "working_archive", descriptor.GetProperty("artifact_id").GetString()!));
            contracts.VerifyArtifact(descriptor, pdf);
            if (mode != OcrMode.Off)
                Assert.Contains("Invoice 12345", await environment.ArchiveTextAsync("jpeg-searchable.pdf", pdf));
        }
        Assert.Equal(originalDigest, SHA256.HashData(input));
        Assert.Equal(input, await File.ReadAllBytesAsync(inputPath));
        environment.AssertClean();
    }

    [Fact]
    public void ImageRuntimeRequiresQualifiedPreparationBinding()
    {
        var options = Options();
        Assert.True(OcrMyPdfEngine.ValidateConfiguration(options));
        options.MaximumDecodedPixels++;
        Assert.False(OcrMyPdfEngine.ValidateConfiguration(options));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneDpiJpegRetainsArchiveResolutionAndRecognizedOrLegitimateBlankText(bool blank)
    {
        var options = Options();
        var input = environment.Input(blank ? "one-dpi-blank.jpg" : "one-dpi-recognition.jpg");
        var requestId = Guid.NewGuid();
        var contracts = new OcrEventContracts(Path.Combine(environment.ContractsRoot, "catalog"), options.ManifestSha256);
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(environment.ContractsRoot, "catalog/vectors/g5.v4.json")));
        var request = JsonNode.Parse(vectors.RootElement.GetProperty("request").GetRawText())!;
        request["request_id"] = requestId.ToString();
        request["snapshot"]!["engine_manifest"]!["digest"] = options.ManifestSha256;
        request["snapshot"]!["effective_options"] = JsonSerializer.SerializeToNode(new
        {
            mode = "auto", languages = new[] { "eng" }, output_type = "pdf",
            pages = (int?)null, clean = "none", deskew = false, rotate = false, rotate_threshold = 12,
            image_dpi = (int?)null, max_image_pixels = (double?)options.MaximumDecodedPixels,
            color_conversion_strategy = "RGB", user_args = (string?)null
        });
        request["snapshot"]!["required_outputs"]!["archive_intent"] = true;
        request["payload"]!["deadline_seconds"] = 120;
        request["options_digest"] = contracts.ReadSnapshot(request["snapshot"]!.ToJsonString()).OptionsDigest;
        var id = Guid.NewGuid().ToString();
        var descriptor = JsonSerializer.SerializeToElement(new { artifact_id = id, role = "processing_input",
            media_type = "image/jpeg", byte_length = input.Length, digest = OcrTestEnvironment.Digest(input) });
        request["payload"]!["input"] = JsonNode.Parse(descriptor.GetRawText());
        request["checksum"]!["digest"] = OcrTestEnvironment.Digest(input);
        var artifactRoot = Path.Combine(environment.Root, requestId.ToString());
        Directory.CreateDirectory(Path.Combine(artifactRoot, "ocr-control", requestId.ToString(), "holds"));
        var folder = Path.Combine(artifactRoot, "ocr", requestId.ToString(), "processing_input");
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, id), input);
        var store = new FileSystemArtifactStore(new ArtifactStorageOptions { Enabled = true, Root = artifactRoot }, contracts, options);
        await store.AcquireHoldAsync(requestId, "processing", ArtifactHoldRole.ServiceProcessing, CancellationToken.None);
        await store.AcquireHoldAsync(requestId, "producer", ArtifactHoldRole.ServiceProducer, CancellationToken.None);
        using var engine = new OcrMyPdfEngine(options, new EngineProcessRunner(options));
        var processor = new OcrProcessor(engine, new EventContracts(Path.Combine(environment.ContractsRoot, "catalog")), options);
        var raw = await new OcrJobProcessor(contracts, store, processor, options).ProcessAsync(request.ToJsonString(),
            Guid.NewGuid(), "processing", "producer");
        using var outcome = JsonDocument.Parse(raw);
        if (outcome.RootElement.GetProperty("event_type").GetString() == "OcrFailed")
        {
            var failure = outcome.RootElement.GetProperty("payload");
            Assert.Fail($"OCR_QUALIFICATION_FAILURE event_type=OcrFailed failure_category={failure.GetProperty("category").GetString()} safe_code={failure.GetProperty("safe_code").GetString()} retryable={failure.GetProperty("retryable").GetBoolean().ToString().ToLowerInvariant()}");
        }
        Assert.Equal("OcrCompleted", outcome.RootElement.GetProperty("event_type").GetString());
        var payload = outcome.RootElement.GetProperty("payload");
        var text = await File.ReadAllTextAsync(Path.Combine(artifactRoot, "ocr", requestId.ToString(), "text",
            payload.GetProperty("text").GetProperty("artifact").GetProperty("artifact_id").GetString()!));
        if (blank) Assert.Equal("", text);
        else Assert.Contains("Invoice 12345", text);
        var archive = payload.GetProperty("archive").GetProperty("artifact");
        var archivePath = Path.Combine(artifactRoot, "ocr", requestId.ToString(), "working_archive", archive.GetProperty("artifact_id").GetString()!);
        var check = await new EngineProcessRunner(options).RunAsync(options.PreparationExecutable,
            ["-I", "-B", "-c", "import pikepdf,sys,json; p=pikepdf.open(sys.argv[1]); print(json.dumps([[int(i.Width),int(i.Height)] for page in p.pages for i in page.images.values()]))", archivePath],
            environment.Root, CancellationToken.None);
        Assert.Equal(0, check.ExitCode);
        using var sizes = JsonDocument.Parse(check.StandardOutput);
        Assert.Contains(sizes.RootElement.EnumerateArray(), size => size[0].GetInt32() >= 1331 && size[1].GetInt32() >= 474);
        var archiveText = await environment.ArchiveTextAsync("one-dpi-output.pdf", await File.ReadAllBytesAsync(archivePath));
        if (blank) Assert.Equal("", archiveText);
        else Assert.Contains("Invoice 12345", archiveText);
        Assert.Equal(input, await File.ReadAllBytesAsync(Path.Combine(folder, id)));
        environment.AssertClean();
    }
}
