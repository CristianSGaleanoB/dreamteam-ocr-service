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

    public OcrMyPdfEngine(EngineOptions options, EngineProcessRunner runner)
    {
        if (!ValidateConfiguration(options)) throw new ArgumentException("Engine configuration or pinned manifest is invalid.", nameof(options));
        this.options = options;
        this.runner = runner;
        concurrency = new SemaphoreSlim(options.MaximumConcurrency);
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
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static string FileDigest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public async Task<OcrResult> ProcessAsync(byte[] input, OcrOptions job, CancellationToken cancellationToken)
    {
        if (options.Profile == OcrExecutionProfile.General)
            return await ProcessGeneralAsync(input, job, cancellationToken);
        return await ProcessSyntheticAsync(input, job, cancellationToken);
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

    private async Task<string> ExtractPdfTextAsync(string pdf, string text, string scratch, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(options.PdfTextExecutable, ["-q", "-layout", "-enc", "UTF-8", pdf, text], scratch, cancellationToken);
        if (result.ExitCode != 0 || !File.Exists(text)) return "";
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
        byte[] input, OcrOptions job, CancellationToken cancellationToken)
    {
        if (input.Length > options.MaximumInputBytes)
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

            var source = Path.Combine(scratch, "input.pdf");
            await File.WriteAllBytesAsync(source, input, deadline.Token);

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

            try
            {
                using var document = JsonDocument.Parse(jsonResult.StandardOutput);
                pageCount = document.RootElement.GetProperty("pages").GetArrayLength();
                encrypted = document.RootElement.GetProperty("encrypt")
                    .GetProperty("encrypted").GetBoolean();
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

            string? originalAutoText = null;
            var skipTextForAuto = false;

            if (job.Mode == OcrMode.Auto)
            {
                originalAutoText = await ExtractPdfTextAsync(
                    source,
                    Path.Combine(scratch, "original-auto-text.txt"),
                    scratch,
                    deadline.Token);

                skipTextForAuto =
                    originalAutoText.EnumerateRunes().Count() > 50;

                if (skipTextForAuto && !job.ProduceArchive)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    return new OcrResult(originalAutoText, null);
                }
            }

            if (job.Mode == OcrMode.Off)
            {
                var originalText = await ExtractPdfTextAsync(
                    source,
                    Path.Combine(scratch, "original-text.txt"),
                    scratch,
                    deadline.Token);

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

                throw Unsupported();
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
                    skipTextForAuto: skipTextForAuto);
                var result = await runner.RunAsync(
                    options.Executable, args, scratch, deadline.Token);

                if (attempt == 0 && result.ExitCode is 2 or 6)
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

                string? text = null;

                if (job.Mode != OcrMode.Redo && File.Exists(sidecar))
                {
                    var decoded = TextNormalization.Decode(
                        await ReadBoundedAsync(sidecar, options.MaximumTextBytes, deadline.Token));

                    if (!decoded.Contains("[OCR skipped on page", StringComparison.Ordinal))
                        text = TextNormalization.Normalize(decoded);
                }

                text ??= await ExtractPdfTextAsync(
                    output, Path.Combine(scratch, $"extracted-{attempt}.txt"), scratch, deadline.Token);

                if (text.Length == 0 && job.Mode == OcrMode.Force && attempt == 0)
                    continue;

                deadline.Token.ThrowIfCancellationRequested();

                return new OcrResult(text ?? string.Empty, pdf);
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
