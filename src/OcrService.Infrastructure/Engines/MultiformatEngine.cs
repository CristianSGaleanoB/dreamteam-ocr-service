using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Engines;

public sealed class MultiformatEngine(IOcrEngine pdfEngine, EngineOptions settings, DocumentDependencies dependencies) : IOcrEngine, IDisposable
{
    private readonly SemaphoreSlim concurrency = new(settings.MaximumConcurrency);
    private readonly EngineProcessRunner runner = new(settings);

    public bool SupportsMediaType(string media) => settings.MultiformatEnabled && DocumentFormats.Extensions.ContainsKey(media) || pdfEngine.SupportsMediaType(media);

    public Task<OcrResult> ProcessAsync(byte[] input, OcrOptions options, CancellationToken ct) =>
        ProcessAsync(new OcrInput(input, "application/pdf"), options, ct);

    public async Task<OcrResult> ProcessAsync(OcrInput input, OcrOptions options, CancellationToken ct)
    {
        if (options.Document is null) return await pdfEngine.ProcessAsync(input, options, ct);
        if (!settings.MultiformatEnabled || !DocumentFormats.Extensions.ContainsKey(input.MediaType)) throw Unsupported();
        if (input.Content.Length < 1 || input.Content.Length > settings.MaximumInputBytes) throw InvalidInput();
        var document = options.Document;
        if (document.MailLayout is < 1 or > 4 || document.FileName != Path.GetFileName(document.FileName) ||
            document.FileName.IndexOfAny(['\0', '\r', '\n', '/', '\\']) >= 0) throw Unsupported();
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(document.TimeZone);
            MultiformatInputValidation.Validate(input.MediaType, input.Content);
        }
        catch (ContractException) { throw InvalidInput(); }
        catch (TimeZoneNotFoundException) { throw Unsupported(); }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.DeadlineSeconds));
        await concurrency.WaitAsync(deadline.Token);
        string? scratch = null;
        Exception? primary = null;
        try
        {
            Directory.CreateDirectory(settings.ScratchRoot);
            scratch = Path.Combine(settings.ScratchRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var original = Path.Combine(scratch, "original" + DocumentFormats.Extensions[input.MediaType]);
            await File.WriteAllBytesAsync(original, input.Content, deadline.Token);
            OcrResult result;
            if (DocumentFormats.IsText(input.MediaType))
            {
                if (options.ProduceArchive) throw Unsupported();
                var extracted = await Helper("extract", original, input.MediaType, scratch, document.TimeZone, deadline.Token);
                result = new(extracted.GetProperty("text").GetString()!, null,
                    new(input.MediaType, null, [], null, null, null, null, "text_extraction"));
            }
            else if (input.MediaType == "message/rfc822")
                result = await ProcessMail(input, original, options, scratch, deadline.Token);
            else if (input.MediaType == "application/pdf" || input.MediaType == "image/jpeg")
            {
                bool? sourceHasText = null;
                if (input.MediaType == "application/pdf")
                {
                    var encryption = await runner.RunAsync(settings.PdfValidationExecutable, ["--is-encrypted", original], scratch, deadline.Token);
                    if (encryption.ExitCode == 0) throw Unsupported();
                    if (encryption.ExitCode != 2) throw InvalidInput();
                }
                var sourceInfo = input.MediaType == "application/pdf"
                    ? await Helper("pdf", original, input.MediaType, scratch, document.TimeZone, deadline.Token) : default;
                var pages = input.MediaType == "application/pdf" ? CheckedPages(sourceInfo) : (int?)null;
                if (input.MediaType == "application/pdf")
                {
                    var probe = Path.Combine(scratch, "original-text.txt");
                    var extracted = await runner.RunAsync(settings.PdfTextExecutable,
                        ["-q", "-layout", "-enc", "UTF-8", original, probe], scratch, deadline.Token);
                    var text = extracted.ExitCode == 0 && File.Exists(probe)
                        ? new UTF8Encoding(false, true).GetString(await ReadFile(probe, settings.MaximumTextBytes, deadline.Token)) : "";
                    sourceHasText = text.Trim().Length > 0 && (sourceInfo.GetProperty("tagged").GetBoolean() || text.Trim().EnumerateRunes().Count() > 50);
                }
                var policyEvidence = new DocumentExtraction(input.MediaType, null, [], pages,
                    input.MediaType == "image/jpeg" ? 1 : null, null, pages, "document_processing") { SourceHasText = sourceHasText };
                var processed = await pdfEngine.ProcessAsync(input, options with { Document = null,
                    ProduceArchive = DocumentExtraction.RequiresArchive(document.ArchivePolicy, policyEvidence) }, deadline.Token);
                var rendition = await InspectArchive(processed.Archive, scratch, document.TimeZone, deadline.Token);
                result = processed with { Extraction = new(input.MediaType, null,
                    input.MediaType == "application/pdf" ? ReadMetadata(sourceInfo) : [], pages,
                    input.MediaType == "image/jpeg" ? 1 : null, rendition, pages,
                    input.MediaType == "application/pdf" ? "document_processing" : options.Mode == OcrMode.Off ? "conversion" : "ocr") { SourceHasText = sourceHasText } };
            }
            else if (DocumentFormats.IsImage(input.MediaType))
            {
                var prepared = Path.Combine(scratch, "prepared.pdf");
                var maximumPixels = options.MaxImagePixels is double requested ? Math.Min(settings.MaximumDecodedPixels, requested) : settings.MaximumDecodedPixels;
                await Run(settings.MultiformatPreparationScript,
                    [original, prepared, input.MediaType, Math.Floor(maximumPixels).ToString("0", CultureInfo.InvariantCulture),
                     settings.MaximumPages.ToString(CultureInfo.InvariantCulture), settings.MaximumPdfBytes.ToString(CultureInfo.InvariantCulture),
                     options.ImageDpi?.ToString(CultureInfo.InvariantCulture) ?? "", options.Mode == OcrMode.Off ? "off" : "ocr"], scratch, deadline.Token);
                using var report = JsonDocument.Parse(await ReadFile(prepared + ".json", OcrProtocol.MaximumEventBytes, deadline.Token));
                var frames = report.RootElement.GetProperty("frames").GetInt32();
                if (frames < 1 || frames > settings.MaximumPages) throw InvalidInput();
                var bytes = await ReadFile(prepared, settings.MaximumPdfBytes, deadline.Token);
                var imageEvidence = new DocumentExtraction(input.MediaType, null, [], null, frames, null, null,
                    options.Mode == OcrMode.Off ? "conversion" : "ocr");
                var produceArchive = DocumentExtraction.RequiresArchive(document.ArchivePolicy, imageEvidence);
                var processed = options.Mode == OcrMode.Off
                    ? new OcrResult("", produceArchive ? bytes : null)
                    : await pdfEngine.ProcessAsync(new OcrInput(bytes, "application/pdf"),
                        options with { Document = null, ProduceArchive = produceArchive }, deadline.Token);
                var rendition = await InspectArchive(processed.Archive, scratch, document.TimeZone, deadline.Token);
                if (rendition is not null && rendition != frames) throw InvalidOutput();
                result = processed with { Extraction = new(input.MediaType, null, [], null, frames, rendition, null,
                    options.Mode == OcrMode.Off ? "conversion" : "ocr") };
            }
            else
            {
                if (!options.ProduceArchive) throw Unsupported();
                var extracted = await dependencies.ExtractAsync(input.Content, input.MediaType, document.FileName, DependencyLimit, deadline.Token, document.CorrelationId ?? "");
                var text = TikaText(extracted);
                var conversionInput = PresentationConversionInput.Prepare(input.Content, input.MediaType, settings.MaximumInputBytes, deadline.Token);
                var archive = await dependencies.ConvertOfficeAsync(conversionInput, input.MediaType, options.OutputType, settings.MaximumPdfBytes, deadline.Token, document.CorrelationId ?? "");
                var pages = await InspectArchive(archive, scratch, document.TimeZone, deadline.Token);
                result = new(text, archive, new(input.MediaType, TikaDate(extracted, document.TimeZone),
                    TikaMetadata(extracted), null, null, pages, pages, "text_extraction"));
            }
            if (result.Archive is not null && result.Extraction is not null)
            {
                var archivePath = Path.Combine(scratch, "final-metadata.pdf");
                await File.WriteAllBytesAsync(archivePath, result.Archive, deadline.Token);
                var archiveInfo = await Helper("pdf", archivePath, "application/pdf", scratch, document.TimeZone, deadline.Token);
                result = result with { Extraction = result.Extraction with { ArchiveMetadata = ReadMetadata(archiveInfo) } };
            }
            if (result.Text.Contains('\0') || new UTF8Encoding(false, true).GetByteCount(result.Text) > settings.MaximumTextBytes ||
                result.Extraction is null || JsonSerializer.SerializeToUtf8Bytes(result.Extraction).Length > OcrProtocol.MaximumEventBytes / 2)
                throw InvalidOutput();
            using var evidence = JsonDocument.Parse(JsonSerializer.Serialize(result.Extraction));
            _ = DocumentExtraction.Read(evidence.RootElement, result.Archive is not null);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception error) when (error is IOException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or ContractException)
        {
            primary = error;
            throw new OcrProcessingException("processing_failed", "OCR_INVALID_OUTPUT", false, error);
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            concurrency.Release();
            if (scratch is not null)
                try { Directory.Delete(scratch, true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { if (primary is null) throw new OcrProcessingException("processing_failed", "OCR_ENGINE_FAILED", false, error); }
        }
    }

    private int DependencyLimit => (int)Math.Min(int.MaxValue, (long)settings.MaximumInputBytes * 2 + settings.MaximumTextBytes + OcrProtocol.MaximumEventBytes);

    private async Task<OcrResult> ProcessMail(OcrInput input, string original, OcrOptions options, string scratch, CancellationToken ct)
    {
        if (!options.ProduceArchive) throw Unsupported();
        var document = options.Document!;
        var extracted = await Helper("extract", original, input.MediaType, scratch, document.TimeZone, ct);
        var html = extracted.GetProperty("html_content").GetString()!;
        var text = extracted.GetProperty("text_prefix").GetString()!;
        if (html.Length > 0)
        {
            var htmlText = await dependencies.ExtractAsync(Encoding.UTF8.GetBytes(html), "text/html", "body.html", DependencyLimit, ct, document.CorrelationId ?? "");
            text += "HTML content: " + Regex.Replace(TikaText(htmlText), @"\s+", " ").Trim();
        }
        text += "\n\n" + extracted.GetProperty("plain_text").GetString();
        var headers = await dependencies.ConvertHtmlAsync(await ReadFile(Path.Combine(scratch, "headers.html"), DependencyLimit, ct), [],
            options.OutputType, settings.MaximumPdfBytes, ct, document.CorrelationId ?? "");
        IReadOnlyList<byte[]> parts = [headers];
        if (html.Length > 0)
        {
            var resources = new List<(string, byte[], string)>();
            foreach (var name in extracted.GetProperty("resources").EnumerateArray())
            {
                var value = name.GetString()!;
                if (!Regex.IsMatch(value, "\\Ainline-resource-[0-9]+\\z", RegexOptions.CultureInvariant)) throw InvalidOutput();
                resources.Add((value, await ReadFile(Path.Combine(scratch, value), settings.MaximumInputBytes, ct), "application/octet-stream"));
            }
            var body = await dependencies.ConvertHtmlAsync(await ReadFile(Path.Combine(scratch, "body.html"), DependencyLimit, ct), resources,
                options.OutputType, settings.MaximumPdfBytes, ct, document.CorrelationId ?? "");
            parts = document.MailLayout switch { 2 => [body, headers], 3 => [body], 4 => [headers], _ => [headers, body] };
        }
        var archive = parts.Count == 1 ? parts[0] : await dependencies.MergeAsync(parts, options.OutputType, settings.MaximumPdfBytes, ct, document.CorrelationId ?? "");
        var pages = await InspectArchive(archive, scratch, document.TimeZone, ct);
        var date = NormalizeDate(extracted.GetProperty("date").GetString(), document.TimeZone);
        return new(text, archive, new(input.MediaType, date, ReadMetadata(extracted), null, null, pages, pages, "text_extraction"));
    }

    private async Task<JsonElement> Helper(string operation, string source, string media, string scratch, string timeZone, CancellationToken ct)
    {
        var output = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".json");
        await Run(settings.MultiformatExtractorScript,
            [operation, source, output, media, DependencyLimit.ToString(CultureInfo.InvariantCulture), timeZone], scratch, ct);
        using var parsed = JsonDocument.Parse(await ReadFile(output, DependencyLimit, ct));
        return parsed.RootElement.Clone();
    }

    private async Task Run(string script, IReadOnlyList<string> arguments, string scratch, CancellationToken ct)
    {
        var result = await runner.RunAsync(settings.PreparationExecutable, ["-I", "-B", script, .. arguments], scratch, ct);
        if (result.ExitCode != 0) throw result.ExitCode switch
        {
            2 or 4 => InvalidInput(), 3 => Unsupported(),
            6 => new OcrProcessingException("processing_failed", "OCR_ENGINE_UNAVAILABLE", true),
            _ => new OcrProcessingException("processing_failed", "OCR_ENGINE_FAILED", false)
        };
    }

    private async Task<int?> InspectArchive(byte[]? archive, string scratch, string timeZone, CancellationToken ct)
    {
        if (archive is null) return null;
        if (archive.Length < 8 || archive.Length > settings.MaximumPdfBytes || !archive.AsSpan().StartsWith("%PDF-"u8)) throw InvalidOutput();
        var path = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".pdf");
        await File.WriteAllBytesAsync(path, archive, ct);
        return CheckedPages(await Helper("pdf", path, "application/pdf", scratch, timeZone, ct));
    }

    private int CheckedPages(JsonElement evidence)
    {
        var pages = evidence.GetProperty("pages").GetInt32();
        if (pages < 1 || pages > settings.MaximumPages) throw InvalidOutput();
        return pages;
    }

    private static IReadOnlyList<DocumentMetadata> ReadMetadata(JsonElement value) =>
        value.GetProperty("metadata").Deserialize<DocumentMetadata[]>() ?? throw InvalidOutput();

    private static string TikaText(JsonElement value)
    {
        if (!value.TryGetProperty("X-TIKA:content", out var text) || text.ValueKind == JsonValueKind.Null) return "";
        return text.ValueKind == JsonValueKind.String ? text.GetString()!.Trim() : throw InvalidOutput();
    }

    private static IReadOnlyList<DocumentMetadata> TikaMetadata(JsonElement value) => value.EnumerateObject()
        .Where(property => property.Name != "X-TIKA:content")
        .Select(property => new DocumentMetadata("", "", property.Name, property.Value.ValueKind == JsonValueKind.Array
            ? property.Value.GetRawText() : property.Value.ToString())).ToArray();

    private static string? TikaDate(JsonElement value, string timeZone)
    {
        foreach (var name in new[] { "dcterms:created", "Creation-Date", "meta:creation-date", "created" })
            if (value.TryGetProperty(name, out var date) && (date.ValueKind != JsonValueKind.Array || date.GetArrayLength() > 0))
                return NormalizeDate(date.ValueKind == JsonValueKind.Array ? date[0].ToString() : date.ToString(), timeZone);
        return null;
    }

    private static string? NormalizeDate(string? value, string timeZone)
    {
        if (value is null) return null;
        if (Regex.IsMatch(value, "(?:Z|[+-][0-9]{2}:[0-9]{2})$", RegexOptions.CultureInvariant) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var offset)) return offset.ToString("O", CultureInfo.InvariantCulture);
        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified),
            TimeZoneInfo.FindSystemTimeZoneById(timeZone).GetUtcOffset(local)).ToString("O", CultureInfo.InvariantCulture);
    }

    private static async Task<byte[]> ReadFile(string path, int maximum, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || info.Length > maximum) throw InvalidOutput();
        await using var input = File.OpenRead(path);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await input.ReadAsync(buffer, ct);
            if (count == 0) break;
            if (output.Length + count > maximum) throw InvalidOutput();
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public static bool ValidateConfiguration(EngineOptions options)
    {
        if (!options.MultiformatEnabled) return true;
        try
        {
            if (!options.IsValid()) return false;
            if (Path.GetDirectoryName(options.MultiformatPreparationScript) != Path.GetDirectoryName(options.PreparationScript)) return false;
            var bytes = File.ReadAllBytes(options.MultiformatManifestPath);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != options.MultiformatManifestSha256) return false;
            using var parsed = JsonDocument.Parse(bytes);
            var manifest = parsed.RootElement;
            if (manifest.GetProperty("revision").GetString() != "multiformat/1" ||
                manifest.GetProperty("base_engine_manifest_sha256").GetString() != options.ManifestSha256 ||
                manifest.GetProperty("contract_manifest_sha256").GetString() != Contracts.CanonicalCatalog.PinnedManifestSha256) return false;
            foreach (var assembly in new[] { typeof(MultiformatEngine).Assembly, typeof(OcrProcessor).Assembly, typeof(G5Contracts).Assembly })
                if (manifest.GetProperty("assemblies").GetProperty(assembly.GetName().Name!).GetString() !=
                    Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(assembly.Location)))) return false;
            foreach (var name in new[] { "engine-requirements.txt", "multiformat-requirements.txt" })
                if (manifest.GetProperty("dependency_locks").GetProperty(name).GetString() !=
                    Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(options.ContractsRoot, name))))) return false;
            foreach (var (key, path) in new[] { ("preparation", options.MultiformatPreparationScript), ("extraction", options.MultiformatExtractorScript) })
            {
                var file = manifest.GetProperty("scripts").GetProperty(key);
                if (file.GetProperty("path").GetString() != path || file.GetProperty("sha256").GetString() !=
                    Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))) return false;
            }
            foreach (var (name, endpoint) in new[] { ("tika", options.TikaEndpoint), ("gotenberg", options.GotenbergEndpoint) })
            {
                var auxiliary = manifest.GetProperty("auxiliaries").GetProperty(name);
                if (auxiliary.GetProperty("endpoint").GetString() != endpoint || auxiliary.GetProperty("external_fetch").GetBoolean() ||
                    !Regex.IsMatch(auxiliary.GetProperty("image_sha256").GetString() ?? "", "\\A[a-f0-9]{64}\\z", RegexOptions.CultureInvariant) ||
                    string.IsNullOrWhiteSpace(auxiliary.GetProperty("version").GetString()) ||
                    name == "gotenberg" && auxiliary.GetProperty("javascript").GetBoolean()) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        { return false; }
    }

    public void Dispose()
    {
        concurrency.Dispose();
        (pdfEngine as IDisposable)?.Dispose();
    }

    private static OcrProcessingException Unsupported() => new("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false);
    private static OcrProcessingException InvalidInput() => new("invalid_input", "OCR_INVALID_INPUT", false);
    private static OcrProcessingException InvalidOutput() => new("processing_failed", "OCR_INVALID_OUTPUT", false);
}
