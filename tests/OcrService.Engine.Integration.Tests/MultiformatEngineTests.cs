using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using OcrService.Application.Artifacts;
using OcrService.Application.Jobs;
using PaperlessAcl.Contracts;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Infrastructure.Engines;

namespace OcrService.Engine.Integration.Tests;

public sealed class MultiformatEngineTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("sd6-multiformat-tests-").FullName;

    [Theory]
    [InlineData("text/plain")]
    [InlineData("text/csv")]
    [InlineData("application/csv")]
    [InlineData("text/markdown")]
    public async Task TextFormatsExtractRealBytesEvenWhenOcrEngineIsUnavailable(string media)
    {
        var options = Options();
        using var http = new HttpClient(new RejectHttp()) { BaseAddress = new("https://unused.invalid/") };
        using var engine = new MultiformatEngine(new UnavailableOcr(), options, new(http, http));
        var bytes = Encoding.UTF8.GetBytes("# Synthetic\nCafé\nalpha,beta\0");
        var original = bytes.ToArray();
        var result = await engine.ProcessAsync(new OcrInput(bytes, media),
            new(Mode: OcrMode.Force, ProduceArchive: false, Document: new("synthetic.txt", "UTC", 1, "text-only")), CancellationToken.None);
        Assert.Equal("# Synthetic\nCafé\nalpha,beta", result.Text);
        Assert.Null(result.Archive);
        Assert.Equal("text_extraction", result.Extraction!.Method);
        Assert.Null(result.Extraction.CanonicalPageCount);
        Assert.Equal(original, bytes);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulEmptyDigitalExtractionPreservesTheRealRenditionWithoutCallingOcr(bool explicitNull)
    {
        var options = Options();
        var script = Path.Combine(root, "synthetic-rendition.py");
        var pdf = Path.Combine(root, "synthetic.pdf");
        await File.WriteAllTextAsync(script, "import pikepdf, sys\nwith pikepdf.Pdf.new() as pdf:\n pdf.add_blank_page()\n pdf.save(sys.argv[1])\n");
        var prepared = await new EngineProcessRunner(options).RunAsync(options.PreparationExecutable,
            ["-I", "-B", script, pdf], root, CancellationToken.None);
        Assert.Equal(0, prepared.ExitCode);
        var rendition = await File.ReadAllBytesAsync(pdf);
        const string media = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
        var metadata = new JsonObject { ["Content-Type"] = media };
        if (explicitNull) metadata["X-TIKA:content"] = null;
        using var http = new HttpClient(new RecordingHttp(request => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = request.RequestUri!.AbsolutePath.EndsWith("rmeta/text", StringComparison.Ordinal)
                ? new StringContent("[" + metadata.ToJsonString() + "]", Encoding.UTF8, "application/json")
                : new ByteArrayContent(rendition)
        }))) { BaseAddress = new("https://dependency.invalid/") };
        using var engine = new MultiformatEngine(new UnavailableOcr(), options, new(http, http));
        var result = await engine.ProcessAsync(new OcrInput("PK\x03\x04synthetic adapter input"u8.ToArray(), media),
            new(ProduceArchive: true, Document: new("synthetic.docx", "UTC", 1, "required", "ce2e962c-3300-4bdc-b9c8-352bfe6330cf")), CancellationToken.None);
        Assert.Equal("", result.Text);
        Assert.Equal(rendition, result.Archive);
        Assert.Equal(1, result.Extraction!.CanonicalPageCount);
        Assert.Equal("text_extraction", result.Extraction.Method);
        metadata["X-TIKA:content"] = 42;
        var invalid = await Assert.ThrowsAsync<OcrProcessingException>(() => engine.ProcessAsync(
            new OcrInput("PK\x03\x04synthetic adapter input"u8.ToArray(), media),
            new(ProduceArchive: true, Document: new("synthetic.docx", "UTC", 1, "required", "ce2e962c-3300-4bdc-b9c8-352bfe6330cf")), CancellationToken.None));
        Assert.Equal("OCR_INVALID_OUTPUT", invalid.SafeCode);
    }

    [Fact]
    public async Task BmpArchivePolicyOverridesTheProvisionalArchiveHintWithoutChangingOcrOptions()
    {
        foreach (var policy in new[] { "auto", "always", "required", "never", "text-only" })
        {
            var required = policy is "auto" or "always" or "required";
            var settings = Options();
            var input = await ImageInput(settings, "BMP");
            var recognition = new RecordingImageOcr();
            using var http = new HttpClient(new RejectHttp());
            using var engine = new MultiformatEngine(recognition, settings, new(http, http));
            var options = new OcrOptions(Mode: OcrMode.Redo, Pages: 1, ProduceArchive: !required,
                ImageDpi: 200, Rotate: true, Deskew: true, Clean: OcrClean.CleanFinal,
                MaxImagePixels: 900_000, Language: "eng+spa", OutputType: "pdfa-2",
                RotateThreshold: 7, ColorConversionStrategy: "CMYK",
                Document: new("synthetic.bmp", "UTC", 1, policy));

            var result = await engine.ProcessAsync(new OcrInput(input, "image/bmp"), options, CancellationToken.None);

            Assert.Equal(options with { Document = null, ProduceArchive = required }, Assert.Single(recognition.Calls));
            Assert.Equal(required, result.Archive is not null);
            Assert.Equal("recognized image", result.Text);
            Assert.Equal("image/bmp", result.Extraction!.SourceMediaType);
            Assert.Equal(1, result.Extraction.SourceFrameCount);
            Assert.Null(result.Extraction.CanonicalPageCount);
            Assert.Equal(required, DocumentExtraction.RequiresArchive(policy, result.Extraction));
        }
    }

    [Theory]
    [InlineData("image/bmp", "BMP")]
    [InlineData("image/png", "PNG")]
    [InlineData("image/tiff", "TIFF")]
    [InlineData("image/gif", "GIF")]
    [InlineData("image/webp", "WEBP")]
    [InlineData("image/heic", "HEIF")]
    public async Task OffImagesConvertWithoutInvokingTheOcrEngine(string media, string format)
    {
        var settings = Options();
        var input = await ImageInput(settings, format);
        using var http = new HttpClient(new RejectHttp());
        using var engine = new MultiformatEngine(new UnavailableOcr(), settings, new(http, http));

        var result = await engine.ProcessAsync(new OcrInput(input, media),
            new(Mode: OcrMode.Off, ProduceArchive: false, OutputType: "pdfa-2",
                Document: new("synthetic" + DocumentFormats.Extensions[media], "UTC", 1, "auto")), CancellationToken.None);

        Assert.Equal("", result.Text);
        Assert.NotNull(result.Archive);
        Assert.Equal("conversion", result.Extraction!.Method);
        Assert.Equal(media, result.Extraction.SourceMediaType);
        Assert.Equal(1, result.Extraction.SourceFrameCount);
        Assert.Equal(1, result.Extraction.RenditionPageCount);
        Assert.Null(result.Extraction.CanonicalPageCount);
    }

    private async Task<byte[]> ImageInput(EngineOptions settings, string format)
    {
        var script = Path.Combine(root, "generate-image.py");
        var source = Path.Combine(root, "synthetic-image");
        await File.WriteAllTextAsync(script, "import sys, pillow_heif\nfrom PIL import Image\npillow_heif.register_heif_opener()\nImage.new('RGB', (64, 48), 'white').save(sys.argv[1], format=sys.argv[2], dpi=(150, 150))\n");
        var generated = await new EngineProcessRunner(settings).RunAsync(settings.PreparationExecutable,
            ["-I", "-B", script, source, format], root, CancellationToken.None);
        Assert.Equal(0, generated.ExitCode);
        return await File.ReadAllBytesAsync(source);
    }

    private sealed class RecordingImageOcr : IOcrEngine
    {
        public List<OcrOptions> Calls { get; } = [];
        public Task<OcrResult> ProcessAsync(byte[] input, OcrOptions options, CancellationToken cancellationToken)
        {
            Calls.Add(options);
            return Task.FromResult(new OcrResult("recognized image", options.ProduceArchive ? input : null));
        }
    }

    [Fact]
    public void ServiceCapabilitiesExactlyMatchRevisionTwoAndDoNotExpandRevisionOne()
    {
        using var profile = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "contracts/catalog/profiles/general-document.v2.json")));
        var media = profile.RootElement.GetProperty("input").GetProperty("media_types").EnumerateArray().Select(value => value.GetString()!).Order().ToArray();
        Assert.Equal(DocumentFormats.Extensions.Keys.Order().ToArray(), media);
        using var old = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "contracts/catalog/profiles/general-document.v1.json")));
        Assert.Equal(2, old.RootElement.GetProperty("input").GetProperty("media_types").GetArrayLength());
    }

    [Fact]
    public async Task ActualTextExtractionTraversesOcrWithBoundMetadataAndArtifactIdentity()
    {
        var options = Options();
        var catalog = Path.Combine(AppContext.BaseDirectory, "contracts/catalog");
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors/g5.v5.json")));
        var contracts = new OcrEventContracts(catalog, vector.RootElement.GetProperty("engine_digest").GetString()!, vector.RootElement.GetProperty("multiformat_engine_digest").GetString());
        var request = JsonNode.Parse(vector.RootElement.GetProperty("request").GetRawText())!;
        var input = Encoding.UTF8.GetBytes("# Invoice 12345\nIndependent actual text extraction.\n");
        var digest = Convert.ToHexStringLower(SHA256.HashData(input));
        request["payload"]!["input"]!["media_type"] = "text/markdown";
        request["payload"]!["input"]!["digest"] = digest;
        request["payload"]!["input"]!["byte_length"] = input.Length;
        request["checksum"]!["digest"] = digest;
        request["snapshot"]!["document_options"]!["file_name"] = "synthetic.md";
        request["snapshot"]!["document_options"]!["archive_policy"] = "text-only";
        request["snapshot"]!["required_outputs"]!["archive_intent"] = false;
        request["options_digest"] = contracts.ReadSnapshot(request["snapshot"]!.ToJsonString()).OptionsDigest;
        using var http = new HttpClient(new RejectHttp()) { BaseAddress = new("https://unused.invalid/") };
        using var engine = new MultiformatEngine(new UnavailableOcr(), options, new(http, http));
        var artifacts = new ActualTextArtifacts(input);
        var processor = new OcrProcessor(engine, new(catalog), options);
        var outcome = await new OcrJobProcessor(contracts, artifacts, processor, options).ProcessAsync(
            request.ToJsonString(), Guid.NewGuid(), "svc-in", "svc-out");
        using var parsed = JsonDocument.Parse(outcome);
        Assert.Equal("OcrCompleted", parsed.RootElement.GetProperty("event_type").GetString());
        Assert.Equal("text/markdown", parsed.RootElement.GetProperty("payload").GetProperty("extraction").GetProperty("source_media_type").GetString());
        Assert.Equal("extraction", parsed.RootElement.GetProperty("payload").GetProperty("processor_kind").GetString());
        Assert.Equal(input, artifacts.Text);
        Assert.Equal("new", contracts.ValidateOutcome(request.ToJsonString(), outcome, 1, digest));
        Assert.Equal("duplicate", contracts.ValidateOutcome(request.ToJsonString(), outcome, 1, digest, outcome));
    }

    [Fact]
    public async Task TikaGetsNoOcrHeadersAndGotenbergPreservesAuthoredIndexes()
    {
        var calls = new List<string>();
        var handler = new RecordingHttp(async request =>
        {
            Assert.Equal("ce2e962c-3300-4bdc-b9c8-352bfe6330cf", request.Headers.GetValues("X-Correlation-ID").Single());
            Assert.Equal("ce2e962c-3300-4bdc-b9c8-352bfe6330cf", request.Headers.GetValues("Gotenberg-Trace").Single());
            calls.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath.EndsWith("rmeta/text", StringComparison.Ordinal))
            {
                Assert.Equal("true", request.Headers.GetValues("X-Tika-OCRskipOcr").Single());
                Assert.Equal("no_ocr", request.Headers.GetValues("X-Tika-PDFOcrStrategy").Single());
                return new(HttpStatusCode.OK) { Content = new StringContent("[{\"Content-Type\":\"application/vnd.openxmlformats-officedocument.wordprocessingml.document\",\"X-TIKA:content\":\" Synthetic digital text \",\"dcterms:created\":\"2026-11-18T12:00:00Z\",\"Author\":\"Synthetic\"}]", Encoding.UTF8, "application/json") };
            }
            var body = await request.Content!.ReadAsStringAsync();
            Assert.Contains("updateIndexes", body);
            Assert.Contains("false", body);
            Assert.Contains("document.docx", body);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent("%PDF-synthetic dependency-boundary"u8.ToArray()) };
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dependency.invalid/") };
        var dependencies = new DocumentDependencies(http, http);
        var input = "PK\x03\x04synthetic contract bytes"u8.ToArray();
        var metadata = await dependencies.ExtractAsync(input,
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "synthetic.docx", 10000, CancellationToken.None, "ce2e962c-3300-4bdc-b9c8-352bfe6330cf");
        Assert.Equal(" Synthetic digital text ", metadata.GetProperty("X-TIKA:content").GetString());
        Assert.Equal("Synthetic", metadata.GetProperty("Author").GetString());
        Assert.NotEmpty(await dependencies.ConvertOfficeAsync(input,
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "pdf", 10000, CancellationToken.None, "ce2e962c-3300-4bdc-b9c8-352bfe6330cf"));
        Assert.Equal(new[] { "/rmeta/text", "/forms/libreoffice/convert" }, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialExtractionAndOversizedResponsesAreFailures(bool oversized)
    {
        using var http = new HttpClient(new RecordingHttp(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(oversized ? new string('x', 2000) : "[{\"X-TIKA:EXCEPTION:runtime\":\"synthetic\",\"X-TIKA:content\":\"partial\"}]")
        }))) { BaseAddress = new("https://dependency.invalid/") };
        await Assert.ThrowsAsync<OcrProcessingException>(() => new DocumentDependencies(http, http)
            .ExtractAsync([1], "text/plain", "synthetic.txt", 1000, CancellationToken.None, "ce2e962c-3300-4bdc-b9c8-352bfe6330cf"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Content-Type\":\"application/pdf\",\"X-TIKA:content\":\"synthetic\"}")]
    public async Task MissingOrMismatchedDetectedFormatsCannotMasqueradeAsOffice(string metadata)
    {
        using var http = new HttpClient(new RecordingHttp(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("[" + metadata + "]") }))) { BaseAddress = new("https://dependency.invalid/") };
        await Assert.ThrowsAsync<OcrProcessingException>(() => new DocumentDependencies(http, http).ExtractAsync([1],
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "synthetic.docx", 10000,
            CancellationToken.None, "ce2e962c-3300-4bdc-b9c8-352bfe6330cf"));
    }

    [Fact]
    public void QualifiedManifestBindsTheActualCodeCatalogScriptsAndAuxiliaries()
    {
        var options = Options();
        options.ContractsRoot = Path.Combine(AppContext.BaseDirectory, "contracts");
        options.Executable = options.PdfTextExecutable = options.PdfValidationExecutable = options.TesseractExecutable =
            options.GhostscriptExecutable = options.LanguageDataPath = "/synthetic/not-executed";
        options.ManifestPath = Path.Combine(root, "base.json");
        options.ManifestSha256 = new string('a', 64);
        options.PreparationScript = Path.Combine(AppContext.BaseDirectory, "Engines/prepare_image.py");
        options.TikaEndpoint = "https://tika.invalid/";
        options.GotenbergEndpoint = "https://gotenberg.invalid/";
        options.MultiformatManifestPath = Path.Combine(root, "multiformat.json");
        static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        var manifest = JsonSerializer.SerializeToNode(new
        {
            revision = "multiformat/1", base_engine_manifest_sha256 = options.ManifestSha256,
            contract_manifest_sha256 = OcrService.Infrastructure.Contracts.CanonicalCatalog.PinnedManifestSha256,
            assemblies = new[] { typeof(MultiformatEngine).Assembly, typeof(OcrProcessor).Assembly, typeof(OcrEventContracts).Assembly }
                .ToDictionary(assembly => assembly.GetName().Name!, assembly => Hash(assembly.Location)),
            dependency_locks = new[] { "engine-requirements.txt", "multiformat-requirements.txt" }
                .ToDictionary(name => name, name => Hash(Path.Combine(options.ContractsRoot, name))),
            scripts = new
            {
                preparation = new { path = options.MultiformatPreparationScript, sha256 = Hash(options.MultiformatPreparationScript) },
                extraction = new { path = options.MultiformatExtractorScript, sha256 = Hash(options.MultiformatExtractorScript) }
            },
            auxiliaries = new
            {
                tika = new { endpoint = options.TikaEndpoint, external_fetch = false, image_sha256 = new string('b', 64), version = "synthetic" },
                gotenberg = new { endpoint = options.GotenbergEndpoint, external_fetch = false, image_sha256 = new string('b', 64), version = "synthetic", javascript = false }
            }
        })!;
        void WriteManifest()
        {
            File.WriteAllText(options.MultiformatManifestPath, manifest.ToJsonString());
            options.MultiformatManifestSha256 = Hash(options.MultiformatManifestPath);
        }
        WriteManifest();
        Assert.True(MultiformatEngine.ValidateConfiguration(options));
        foreach (var field in new[] { "external_fetch", "javascript" })
        {
            manifest["auxiliaries"]!["gotenberg"]![field] = true;
            WriteManifest();
            Assert.False(MultiformatEngine.ValidateConfiguration(options));
            manifest["auxiliaries"]!["gotenberg"]![field] = false;
        }
        manifest["assemblies"]![typeof(MultiformatEngine).Assembly.GetName().Name!] = new string('c', 64);
        WriteManifest();
        Assert.False(MultiformatEngine.ValidateConfiguration(options));
        options.MultiformatEnabled = false;
        Assert.True(MultiformatEngine.ValidateConfiguration(options));
    }

    private EngineOptions Options() => new()
    {
        Profile = OcrExecutionProfile.General, MultiformatEnabled = true, ImagePreparationEnabled = true,
        PreparationExecutable = Environment.GetEnvironmentVariable("OCR_MULTIFORMAT_TEST_PYTHON") ?? "/opt/ocr/bin/python",
        MultiformatExtractorScript = Path.Combine(AppContext.BaseDirectory, "Engines/process_multiformat.py"),
        MultiformatPreparationScript = Path.Combine(AppContext.BaseDirectory, "Engines/prepare_multiformat.py"),
        ProcessSessionExecutable = "/usr/bin/setsid", ScratchRoot = root, MaximumConcurrency = 2,
        MaximumInputBytes = 2_000_000, MaximumTextBytes = 1_000_000, MaximumPdfBytes = 2_000_000,
        MaximumCapturedCharacters = 4096, MaximumPages = 10, MaximumDecodedPixels = 1_000_000, DeadlineSeconds = 30
    };

    private sealed class UnavailableOcr : IOcrEngine
    {
        public Task<OcrResult> ProcessAsync(byte[] input, OcrOptions options, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("OCR must not process digital text.");
    }

    private sealed class RejectHttp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Plain text must not require an auxiliary service.");
    }

    private sealed class RecordingHttp(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    private sealed class ActualTextArtifacts(byte[] input) : IArtifactStore
    {
        public byte[]? Text { get; private set; }
        public Task AcquireHoldAsync(Guid requestId, string holderId, ArtifactHoldRole role, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReleaseHoldAsync(Guid requestId, string holderId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<byte[]> ReadInputAsync(Guid requestId, JsonElement inputArtifact, string holderId, CancellationToken cancellationToken) => Task.FromResult(input);
        public Task<JsonElement> WriteOutputAsync(Guid requestId, string role, ReadOnlyMemory<byte> content, string holderId, CancellationToken cancellationToken)
        {
            Assert.Equal("text", role);
            Text = content.ToArray();
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                artifact_id = Guid.NewGuid(), role, media_type = "text/plain", byte_length = content.Length,
                digest = Convert.ToHexStringLower(SHA256.HashData(content.Span))
            }));
        }
    }

    public void Dispose() => Directory.Delete(root, true);
}
