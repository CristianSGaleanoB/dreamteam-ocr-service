using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using System.Security.Cryptography;
using System.Text.Json;

namespace OcrService.Infrastructure.Engines;

public sealed class OcrMyPdfEngine : IOcrEngine, IDisposable
{
    private readonly EngineOptions options;
    private readonly EngineProcessRunner runner;
    private readonly SemaphoreSlim concurrency;
    private readonly InputPreparation preparation;

    public OcrMyPdfEngine(EngineOptions options, EngineProcessRunner runner)
    {
        if (!ValidateConfiguration(options)) throw new ArgumentException("Engine configuration or pinned manifest is invalid.", nameof(options));
        this.options = options;
        this.runner = runner;
        concurrency = new SemaphoreSlim(options.MaximumConcurrency);
        preparation = new InputPreparation(options.ImagePreparationEnabled
            ? [new PdfInputPreparation(), new ImageInputPreparation(options, runner)]
            : [new PdfInputPreparation()]);
    }

    public static bool ValidateConfiguration(EngineOptions options)
    {
        if (!OperatingSystem.IsLinux() || !options.IsValid()) return false;
        try
        {
            if (!Directory.Exists(options.ContractsRoot)) return false;
            var bytes = File.ReadAllBytes(options.ManifestPath);
            if (FileDigest(bytes) != options.ManifestSha256) return false;
            using var document = JsonDocument.Parse(bytes);
            var manifest = document.RootElement;
            if (options.Profile == OcrExecutionProfile.General &&
                manifest.GetProperty("host_revision").GetString() != "svc-2/4") return false;
            if (manifest.GetProperty("execution_config_digest").GetString() != options.ExecutionConfigurationDigest ||
                PaperlessAcl.Contracts.JsonCanonicalization.Digest(manifest.GetProperty("execution_config").GetRawText()) != options.ExecutionConfigurationDigest ||
                manifest.GetProperty("language_data_path").GetString() != options.LanguageDataPath ||
                FileDigest(File.ReadAllBytes(options.LanguageDataPath)) != manifest.GetProperty("language_data_digest").GetString()) return false;
            foreach (var (name, path) in new Dictionary<string, string>
            {
                ["ocrmypdf"] = options.Executable, ["poppler"] = options.PdfTextExecutable,
                ["qpdf"] = options.PdfValidationExecutable, ["tesseract"] = options.TesseractExecutable,
                ["ghostscript"] = options.GhostscriptExecutable, ["setsid"] = options.ProcessSessionExecutable
            })
            {
                var tool = manifest.GetProperty("tool_files").GetProperty(name);
                if (tool.GetProperty("path").GetString() != path ||
                    FileDigest(File.ReadAllBytes(path)) != tool.GetProperty("sha256").GetString()) return false;
            }
            if (options.ImagePreparationEnabled)
            {
                var prepared = manifest.GetProperty("input_preparation");
                if (prepared.GetProperty("revision").GetString() != "image-preparation/3" ||
                    prepared.GetProperty("script_path").GetString() != options.PreparationScript ||
                    prepared.GetProperty("script_sha256").GetString() != FileDigest(File.ReadAllBytes(options.PreparationScript)) ||
                    prepared.GetProperty("executable_path").GetString() != options.PreparationExecutable ||
                    prepared.GetProperty("executable_sha256").GetString() != FileDigest(File.ReadAllBytes(options.PreparationExecutable)) ||
                    prepared.GetProperty("maximum_decoded_pixels").GetInt64() != options.MaximumDecodedPixels ||
                    prepared.GetProperty("maximum_frames").GetInt32() != options.MaximumPages)
                    return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static string FileDigest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public bool SupportsMediaType(string mediaType) => preparation.Supports(mediaType);
    public IReadOnlyCollection<string> SupportedMediaTypes => preparation.MediaTypes;

    public Task<OcrResult> ProcessAsync(byte[] input, OcrOptions job, CancellationToken cancellationToken) =>
        ProcessAsync(new OcrInput(input, "application/pdf"), job, cancellationToken);

    public Task<OcrResult> ProcessAsync(OcrInput input, OcrOptions job, CancellationToken cancellationToken)
    {
        if (!SupportsMediaType(input.MediaType) || (options.Profile != OcrExecutionProfile.General && input.MediaType != "application/pdf"))
            throw Unsupported();
        return options.Profile == OcrExecutionProfile.General
            ? ProcessGeneralAsync(input, job, cancellationToken)
            : ProcessSyntheticAsync(input.Content, job, cancellationToken);
    }

    public async Task<OcrResult> ProcessSyntheticAsync(byte[] input, OcrOptions job, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var digest = Convert.ToHexStringLower(SHA256.HashData(input));
        if (!options.SyntheticInputSha256s.Contains(digest, StringComparer.Ordinal))
            throw new OcrProcessingException("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.DeadlineSeconds));
        var acquired = false;
        string? scratch = null;
        Exception? primaryFailure = null;
        try
        {
            await concurrency.WaitAsync(deadline.Token);
            acquired = true;
            Directory.CreateDirectory(options.ScratchRoot);
            scratch = Path.Combine(options.ScratchRoot, Guid.NewGuid().ToString("N"));
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
            Directory.CreateDirectory(scratch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var source = Path.Combine(scratch, "input.pdf");
            await File.WriteAllBytesAsync(source, input, deadline.Token);
            await ValidateInputAsync(source, scratch, deadline.Token);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var output = Path.Combine(scratch, $"archive-{attempt}.pdf");
                var sidecar = Path.Combine(scratch, $"sidecar-{attempt}.txt");
                var result = await runner.RunAsync(options.Executable,
                    ["--force-ocr", "--language", job.Language, "--output-type", job.OutputType,
                     "--jobs", "1", "--no-progress-bar", "--sidecar", sidecar, source, output], scratch, deadline.Token);
                if (attempt == 0 && result.ExitCode is 2 or 6) continue;
                RequireEngineSuccess(result.ExitCode);
                var pdf = await ReadBoundedAsync(output, options.MaximumPdfBytes, deadline.Token);
                if (!pdf.AsSpan().StartsWith("%PDF-"u8)) throw InvalidOutput();
                var check = await runner.RunAsync(options.PdfValidationExecutable, ["--check", output], scratch, deadline.Token);
                var pages = await runner.RunAsync(options.PdfValidationExecutable, ["--show-npages", output], scratch, deadline.Token);
                if (check.ExitCode != 0 || pages.ExitCode != 0 || pages.StandardOutput.Trim() != "1") throw InvalidOutput();
                string? text = null;
                if (File.Exists(sidecar))
                {
                    var decoded = TextNormalization.Decode(await ReadBoundedAsync(sidecar, options.MaximumTextBytes, deadline.Token));
                    if (!decoded.Contains("[OCR skipped on page", StringComparison.Ordinal)) text = TextNormalization.Normalize(decoded);
                }
                text ??= await ExtractPdfTextAsync(output, Path.Combine(scratch, $"extracted-{attempt}.txt"), scratch, deadline.Token);
                if (text.Length == 0 && attempt == 0) continue;
                deadline.Token.ThrowIfCancellationRequested();
                return new OcrResult(text, pdf);
            }
            throw new InvalidOperationException("The bounded engine loop must return or fail.");
        }
        catch (OperationCanceledException error)
        {
            primaryFailure = error;
            if (cancellationToken.IsCancellationRequested) throw;
            throw new OcrProcessingException("deadline_exceeded", "OCR_DEADLINE_EXCEEDED", false, error);
        }
        catch (OcrProcessingException error) { primaryFailure = error; throw; }
        catch (Exception error)
        {
            primaryFailure = error;
            throw new OcrProcessingException("internal_failure", "OCR_INTERNAL_ERROR", false, error);
        }
        finally
        {
            try { if (scratch is not null) Directory.Delete(scratch, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (primaryFailure is null) throw new OcrProcessingException("internal_failure", "OCR_INTERNAL_ERROR", false, error);
                primaryFailure.Data["scratch_cleanup_failed"] = true;
            }
            finally { if (acquired) concurrency.Release(); }
        }
    }

    private async Task ValidateInputAsync(string input, string scratch, CancellationToken cancellationToken)
    {
        var encryption = await runner.RunAsync(options.PdfValidationExecutable, ["--is-encrypted", input], scratch, cancellationToken);
        if (encryption.ExitCode == 0) throw Unsupported();
        var result = await runner.RunAsync(options.PdfValidationExecutable,
            ["--json", "--json-stream-data=none", "--json-key=pages", "--json-key=encrypt", "--json-key=qpdf", input], scratch, cancellationToken);
        if (result.ExitCode != 0) throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false);
        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            if (document.RootElement.GetProperty("pages").GetArrayLength() != 1 ||
                document.RootElement.GetProperty("encrypt").GetProperty("encrypted").GetBoolean()) throw Unsupported();
            var image = false;
            void Inspect(JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in element.EnumerateObject())
                    {
                        if (property.Name is "/AcroForm" or "/Sig" or "/SigFlags" or "/Font") throw Unsupported();
                        if (property.Name == "/Type" && property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() == "/Sig") throw Unsupported();
                        if (property.Name == "/Subtype" && property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() == "/Image") image = true;
                        Inspect(property.Value);
                    }
                }
                else if (element.ValueKind == JsonValueKind.Array)
                    foreach (var value in element.EnumerateArray()) Inspect(value);
            }
            Inspect(document.RootElement);
            if (!image) throw Unsupported();
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false, error);
        }
        if ((await ExtractPdfTextAsync(input, Path.Combine(scratch, "input.txt"), scratch, cancellationToken)).Length != 0)
            throw Unsupported();
    }

    private async Task<string> ExtractPdfTextAsync(string pdf, string text, string scratch, CancellationToken cancellationToken,
        bool required = false)
    {
        var result = await runner.RunAsync(options.PdfTextExecutable, ["-q", "-layout", "-enc", "UTF-8", pdf, text], scratch, cancellationToken);
        if (result.ExitCode != 0 || !File.Exists(text))
        {
            // A failed optional input probe may still proceed to OCR. A required result
            // extraction must not turn process failure into a successful blank document.
            if (required) throw InvalidOutput();
            return "";
        }
        return TextNormalization.Normalize(TextNormalization.Decode(await ReadBoundedAsync(text, options.MaximumTextBytes, cancellationToken)));
    }

    private static async Task<byte[]> ReadBoundedAsync(string path, int maximumBytes, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || info.Length > maximumBytes) throw InvalidOutput();
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        if (bytes.Length > maximumBytes) throw InvalidOutput();
        return bytes;
    }

    private static void RequireEngineSuccess(int code)
    {
        if (code == 0) return;
        throw code switch
        {
            2 => new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false),
            3 => new OcrProcessingException("processing_failed", "OCR_ENGINE_UNAVAILABLE", true),
            4 or 10 => InvalidOutput(),
            6 or 8 => Unsupported(),
            1 or 9 => new OcrProcessingException("internal_failure", "OCR_INTERNAL_ERROR", false),
            _ => new OcrProcessingException("processing_failed", "OCR_ENGINE_FAILED", false)
        };
    }

    private static OcrProcessingException Unsupported() => new("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false);
    private static OcrProcessingException InvalidOutput() => new("processing_failed", "OCR_INVALID_OUTPUT", false);

    private async Task<OcrResult> ProcessGeneralAsync(
        OcrInput input, OcrOptions job, CancellationToken cancellationToken)
    {
        if (input.Content.Length == 0 || input.Content.Length > options.MaximumInputBytes)
            throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false);

        cancellationToken.ThrowIfCancellationRequested();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.DeadlineSeconds));

        var acquired = false;
        string? scratch = null;
        Exception? primaryFailure = null;

        try
        {
            await concurrency.WaitAsync(deadline.Token);
            acquired = true;

            Directory.CreateDirectory(options.ScratchRoot);
            scratch = Path.Combine(options.ScratchRoot, Guid.NewGuid().ToString("N"));

            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException();

            Directory.CreateDirectory(scratch,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var prepared = await preparation.PrepareAsync(input, job, scratch, deadline.Token);
            var source = prepared.PdfPath;

            // Reject encrypted PDFs before structural JSON validation.
            var inputEncryptionCheck = await runner.RunAsync(
                options.PdfValidationExecutable, ["--is-encrypted", source], scratch, deadline.Token);

            if (inputEncryptionCheck.ExitCode == 0)
                throw Unsupported();
            if (inputEncryptionCheck.ExitCode != 2)
                throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false);

            // Validate the structure of the unencrypted PDF.
            var jsonResult = await runner.RunAsync(
                options.PdfValidationExecutable,
                [
                    "--json", "--json-stream-data=none", "--json-key=pages",
                    "--json-key=encrypt", "--json-key=qpdf", source
                ],
                scratch, deadline.Token);

            if (jsonResult.ExitCode is not (0 or 3))
            {
                throw new OcrProcessingException(
                    "invalid_input", "OCR_INVALID_INPUT", false);
            }
            int pageCount;
            bool encrypted;
            bool tagged;

            try
            {
                using var document = JsonDocument.Parse(jsonResult.StandardOutput);
                pageCount = document.RootElement.GetProperty("pages").GetArrayLength();
                encrypted = document.RootElement.GetProperty("encrypt")
                    .GetProperty("encrypted").GetBoolean();
                tagged = IsTaggedPdf(document.RootElement);
            }
            catch (Exception error) when (
                error is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false, error);
            }

            if (encrypted)
                throw Unsupported();

            if (pageCount < 1 || pageCount > options.MaximumPages)
                throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false);

            // Reject signed PDFs using parsed qpdf structure.

            var originalPdfText = "";
            var originalHasText = false;
            var skipTextForAuto = false;

            if (input.MediaType == "application/pdf")
            {
                originalPdfText = await ExtractPdfTextAsync(
                    source,
                    Path.Combine(scratch, "original-auto-text.txt"),
                    scratch,
                    deadline.Token,
                    required: job.Mode == OcrMode.Off);

                originalHasText = originalPdfText.Length > 0 &&
                    (tagged || originalPdfText.EnumerateRunes().Count() > 50);
            }

            if (job.Mode == OcrMode.Auto)
            {
                skipTextForAuto = originalHasText;

                if (skipTextForAuto && !job.ProduceArchive)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    return new OcrResult(originalPdfText, null);
                }
            }

            if (job.Mode == OcrMode.Off)
            {
                var originalText = originalPdfText;

                if (!job.ProduceArchive)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    return new OcrResult(originalText, null);
                }

                if (string.Equals(
                    job.OutputType,
                    "pdf",
                    StringComparison.OrdinalIgnoreCase))
                {
                    var originalPdf = await ReadBoundedAsync(
                        source,
                        options.MaximumPdfBytes,
                        deadline.Token);

                    deadline.Token.ThrowIfCancellationRequested();
                    return new OcrResult(originalText, originalPdf);
                }
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var output = Path.Combine(scratch, $"archive-{attempt}.pdf");
                var sidecar = Path.Combine(scratch, $"sidecar-{attempt}.txt");
                var args = EngineArgumentBuilder.Build(
                    job,
                    source,
                    output,
                    sidecar,
                    skipTextForAuto: skipTextForAuto,
                    forceOcr: attempt > 0 && job.Mode != OcrMode.Off);
                var result = await runner.RunAsync(
                    options.Executable, args, scratch, deadline.Token);

                if (job.Mode != OcrMode.Off && attempt == 0 && result.ExitCode is 2 or 6)
                    continue;

                RequireEngineSuccess(result.ExitCode);

                var pdf = await ReadBoundedAsync(output, options.MaximumPdfBytes, deadline.Token);

                if (!pdf.AsSpan().StartsWith("%PDF-"u8))
                    throw InvalidOutput();

                var check = await runner.RunAsync(
                    options.PdfValidationExecutable, ["--check", output], scratch, deadline.Token);
                var pages = await runner.RunAsync(
                    options.PdfValidationExecutable, ["--show-npages", output], scratch, deadline.Token);

                if (check.ExitCode != 0 || pages.ExitCode != 0)
                    throw InvalidOutput();

                // Ensure the generated PDF is not encrypted.
                var outputEncryptionCheck = await runner.RunAsync(
                    options.PdfValidationExecutable, ["--is-encrypted", output], scratch, deadline.Token);

                if (outputEncryptionCheck.ExitCode != 2)
                    throw InvalidOutput();

                if (!int.TryParse(pages.StandardOutput.Trim(), out var outPages) ||
                    outPages < 1 || outPages > options.MaximumPages || outPages != pageCount)
                    throw InvalidOutput();

                string? text = job.Mode == OcrMode.Off ? originalPdfText : null;

                if (job.Mode != OcrMode.Redo && File.Exists(sidecar))
                {
                    var decoded = TextNormalization.Decode(
                        await ReadBoundedAsync(sidecar, options.MaximumTextBytes, deadline.Token));

                    if (!decoded.Contains("[OCR skipped on page", StringComparison.Ordinal))
                    {
                        var normalized = TextNormalization.Normalize(decoded);
                        if (normalized.Length > 0) text = normalized;
                    }
                }

                text ??= await ExtractPdfTextAsync(
                    output, Path.Combine(scratch, $"extracted-{attempt}.txt"), scratch, deadline.Token, required: true);

                if (job.Mode != OcrMode.Off && text.Length == 0 && attempt == 0)
                    continue;

                if (text.Length == 0 && originalHasText)
                    text = originalPdfText;

                deadline.Token.ThrowIfCancellationRequested();

                return new OcrResult(text, job.ProduceArchive ? pdf : null);
            }

            throw new InvalidOperationException("The bounded engine loop must return or fail.");
        }
        catch (OperationCanceledException error)
        {
            primaryFailure = error;

            if (cancellationToken.IsCancellationRequested)
                throw;

            throw new OcrProcessingException(
                "deadline_exceeded", "OCR_DEADLINE_EXCEEDED", false, error);
        }
        catch (OcrProcessingException error)
        {
            primaryFailure = error;
            throw;
        }
        catch (Exception error)
        {
            primaryFailure = error;
            throw new OcrProcessingException(
                "internal_failure", "OCR_INTERNAL_ERROR", false, error);
        }
        finally
        {
            try
            {
                if (scratch is not null)
                    Directory.Delete(scratch, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (primaryFailure is null)
                    throw new OcrProcessingException(
                        "internal_failure", "OCR_INTERNAL_ERROR", false, error);

                primaryFailure.Data["scratch_cleanup_failed"] = true;
            }
            finally
            {
                if (acquired)
                    concurrency.Release();
            }
        }
    }

    private static bool IsTaggedPdf(JsonElement document)
    {
        if (!document.TryGetProperty("qpdf", out var sections) || sections.ValueKind != JsonValueKind.Array ||
            sections.GetArrayLength() < 2 || sections[1].ValueKind != JsonValueKind.Object)
            return false;
        var objects = sections[1];
        JsonElement Resolve(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String &&
                objects.TryGetProperty("obj:" + value.GetString(), out var indirect) &&
                indirect.ValueKind == JsonValueKind.Object && indirect.TryGetProperty("value", out var resolved))
                return resolved;
            return value;
        }
        if (!objects.TryGetProperty("trailer", out var trailer) || trailer.ValueKind != JsonValueKind.Object ||
            !trailer.TryGetProperty("value", out var dictionary) || dictionary.ValueKind != JsonValueKind.Object ||
            !dictionary.TryGetProperty("/Root", out var root))
            return false;
        var catalog = Resolve(root);
        if (catalog.ValueKind != JsonValueKind.Object || !catalog.TryGetProperty("/MarkInfo", out var markInfo))
            return false;
        var markDictionary = Resolve(markInfo);
        return markDictionary.ValueKind == JsonValueKind.Object &&
            markDictionary.TryGetProperty("/Marked", out var marked) && Resolve(marked).ValueKind == JsonValueKind.True;
    }

    // Inspect qpdf's parsed PDF objects, not raw PDF bytes. AcroForm alone is not a signature.
    private static bool HasSignatureOrAcroForm(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("qpdf", out var objects) ||
                objects.ValueKind != JsonValueKind.Array)
            {
                throw new OcrProcessingException(
                    "invalid_input",
                    "OCR_INVALID_INPUT",
                    false);
            }
            static bool ContainsSignature(JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.Array)
                    return element.EnumerateArray().Any(ContainsSignature);
                if (element.ValueKind != JsonValueKind.Object) return false;
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name is "/FT" or "/Type" &&
                        property.Value.ValueKind == JsonValueKind.String &&
                        property.Value.GetString() == "/Sig") return true;
                    if (property.Name == "/ByteRange") return true;
                    if (ContainsSignature(property.Value)) return true;
                }
                return false;
            }
            return ContainsSignature(objects);
        }
        catch (JsonException error)
        {
            throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false, error);
        }
    }

    public void Dispose() => concurrency.Dispose();
}
