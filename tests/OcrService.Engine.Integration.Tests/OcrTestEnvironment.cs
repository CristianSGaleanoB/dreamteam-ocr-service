using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.Json;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Infrastructure.Contracts;
using OcrService.Infrastructure.Engines;
using PaperlessAcl.Contracts;

namespace OcrService.Engine.Integration.Tests;

public sealed class OcrTestEnvironment : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("svc2-g5-").FullName;
    public string Scratch => Path.Combine(Root, "scratch");
    public string ContractsRoot => Path.Combine(AppContext.BaseDirectory, "contracts");

    public OcrTestEnvironment()
    {
        using var process = Process.Start(new ProcessStartInfo("/opt/ocr/bin/python")
        {
            ArgumentList = { "-B", Path.Combine(AppContext.BaseDirectory, "Fixtures", "generate.py"), Root },
            UseShellExecute = false
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    public byte[] Input(string name = "recognition.pdf") => File.ReadAllBytes(Path.Combine(Root, name));

    public EngineOptions Options()
    {
        var options = new EngineOptions
        {
            Executable = "/opt/ocr/bin/ocrmypdf", PdfTextExecutable = "/usr/bin/pdftotext",
            PdfValidationExecutable = "/usr/bin/qpdf", TesseractExecutable = "/usr/bin/tesseract",
            GhostscriptExecutable = "/usr/bin/gs", ProcessSessionExecutable = "/usr/bin/setsid",
            LanguageDataPath = "/usr/share/tesseract-ocr/5/tessdata/eng.traineddata",
            ScratchRoot = Scratch, ContractsRoot = ContractsRoot,
            DeadlineSeconds = 120, MaximumConcurrency = 1, MaximumTextBytes = 2097152,
            MaximumPdfBytes = 20971520, MaximumCapturedCharacters = 2097152,
            SyntheticInputSha256s = Directory.GetFiles(Root, "*.pdf").Select(p => Digest(File.ReadAllBytes(p))).ToArray()
        };
        options.ManifestPath = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".json");
        File.Copy(Path.Combine(ContractsRoot, "engine-manifest.json"), options.ManifestPath);
        options.ManifestSha256 = Digest(File.ReadAllBytes(options.ManifestPath));
        return options;
    }

    public void VerifySnapshot(EngineOptions options)
    {
        var validator = new OcrEventContracts(CanonicalCatalog.Verify(ContractsRoot), options.ManifestSha256);
        var snapshot = JsonSerializer.Serialize(new
        {
            digest_algorithm = "sha256-jcs/1",
            profile = new { id = "raster-pdf-force-eng", revision = 1, semantic_digest = validator.ProfileDigest },
            engine_manifest = new { algorithm = "sha256", digest = options.ManifestSha256 },
            effective_options = new
            {
                mode = "force", languages = new[] { "eng" }, output_type = "pdf", pages = (int?)null,
                clean = "none", deskew = false, rotate = false, rotate_threshold = 12,
                image_dpi = (int?)null, max_image_pixels = (double?)null,
                color_conversion_strategy = "RGB", user_args = (string?)null
            },
            required_outputs = new { text = true, archive_intent = true }
        });
        Assert.NotEmpty(validator.ReadSnapshot(snapshot).CanonicalJson);
    }

    public void PinManifest(EngineOptions options)
    {
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(ContractsRoot, "engine-manifest.json")))!;
        if (options.Profile == OcrExecutionProfile.General) manifest["host_revision"] = "svc-2/4";
        var settings = new JsonObject
        {
            ["deadline_seconds"] = options.DeadlineSeconds, ["maximum_concurrency"] = options.MaximumConcurrency,
            ["maximum_text_bytes"] = options.MaximumTextBytes, ["maximum_pdf_bytes"] = options.MaximumPdfBytes,
            ["maximum_captured_characters"] = options.MaximumCapturedCharacters, ["jobs"] = 1, ["omp_thread_limit"] = 1
        };
        manifest["execution_config"] = settings;
        manifest["execution_config_digest"] = JsonCanonicalization.Digest(settings.ToJsonString());
        foreach (var (name, path) in new Dictionary<string, string>
        {
            ["ocrmypdf"] = options.Executable, ["poppler"] = options.PdfTextExecutable,
            ["qpdf"] = options.PdfValidationExecutable, ["tesseract"] = options.TesseractExecutable,
            ["ghostscript"] = options.GhostscriptExecutable, ["setsid"] = options.ProcessSessionExecutable
        })
        {
            manifest["tool_files"]![name]!["path"] = path;
            manifest["tool_files"]![name]!["sha256"] = Digest(File.ReadAllBytes(path));
        }
        options.ManifestPath = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(options.ManifestPath, manifest.ToJsonString());
        options.ManifestSha256 = Digest(File.ReadAllBytes(options.ManifestPath));
    }

    public OcrProcessor Processor(EngineOptions options) => new(new OcrMyPdfEngine(options, new EngineProcessRunner(options)),
        CanonicalCatalog.LoadEventContracts(ContractsRoot));

    public string FakeEngine(string body)
    {
        var path = Path.Combine(Root, Guid.NewGuid().ToString("N") + "-engine");
        File.WriteAllText(path, "#!/opt/ocr/bin/python\nimport sys, pathlib, shutil, time, os, subprocess\n" + body);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    public void AssertClean() => Assert.True(!Directory.Exists(Scratch) || !Directory.EnumerateFileSystemEntries(Scratch).Any());
    public async Task<string> ArchiveTextAsync(string filename, byte[] archive)
    {
        var path = Path.Combine(Root, "output-" + filename);
        var text = path + ".txt";
        await File.WriteAllBytesAsync(path, archive);
        var options = Options();
        var result = await new EngineProcessRunner(options).RunAsync(options.PdfTextExecutable,
            ["-q", "-layout", "-enc", "UTF-8", path, text], Root, CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        return TextNormalization.Normalize(TextNormalization.Decode(await File.ReadAllBytesAsync(text)));
    }

    public void ExportResult(string filename, OcrResult result, string archiveText)
    {
        var root = Environment.GetEnvironmentVariable("SVC2_EVIDENCE_DIRECTORY");
        if (root is null) return;
        Directory.CreateDirectory(root);
        File.Copy(Path.Combine(Root, filename), Path.Combine(root, filename), true);
        File.Copy(Path.Combine(Root, "fixtures.json"), Path.Combine(root, "fixtures.json"), true);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "generate.py"), Path.Combine(root, "generate.py"), true);
        File.WriteAllText(Path.Combine(root, filename + ".service.json"), JsonSerializer.Serialize(new
        {
            input_sha256 = Digest(Input(filename)), text = result.Text, archive_text = archiveText,
            working_pdf_sha256 = Digest(result.Archive!), working_pdf_bytes = result.Archive!.Length
        }));
    }
    public static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public void Dispose() => Directory.Delete(Root, true);
}
