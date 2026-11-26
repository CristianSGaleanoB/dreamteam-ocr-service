using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

public sealed record CloudPreparedDocument(CloudPreparationCheckpoint Evidence, byte[]? PreparedInput, OcrResult? Completed);

public sealed partial class CloudDocumentPreparation
{
    public async Task<CloudPreparedDocument> PrepareAsync(OcrInput input, OcrOptions options, CloudDocumentTools tools,
        DocumentDependencies dependencies, CancellationToken ct, int? maximumDirectBytes = null)
    {
        if (input.Content.Length < 1 || input.Content.Length > limits.MaximumInputBytes || !DocumentFormats.Extensions.ContainsKey(input.MediaType))
            throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false);
        var document = options.Document ?? throw Unsupported();
        if (document.FileName != Path.GetFileName(document.FileName) || document.FileName.IndexOfAny(['\0', '\r', '\n', '/', '\\']) >= 0 ||
            document.MailLayout is < 1 or > 4) throw Unsupported();
        _ = TimeZoneInfo.FindSystemTimeZoneById(document.TimeZone);
        try { MultiformatInputValidation.Validate(input.MediaType, input.Content); }
        catch (ContractException) { throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false); }
        if (DocumentFormats.IsText(input.MediaType)) return Completed(PrepareText(input, options), options);
        return await tools.InScratchAsync(async scratch =>
        {
            var original = Path.Combine(scratch, "source" + DocumentFormats.Extensions[input.MediaType]);
            await File.WriteAllBytesAsync(original, input.Content, ct);
            if (input.MediaType == "message/rfc822")
                return Completed(await PrepareMailAsync(input, options, original, scratch, tools, dependencies, ct), options);
            if (input.MediaType != "application/pdf" && !DocumentFormats.IsImage(input.MediaType))
            {
                if (!options.ProduceArchive) throw Unsupported();
                var metadata = await dependencies.ExtractAsync(input.Content, input.MediaType, document.FileName, DependencyLimit, ct, document.CorrelationId ?? "");
                var conversion = PresentationConversionInput.Prepare(input.Content, input.MediaType, limits.MaximumInputBytes, ct);
                var archive = await dependencies.ConvertOfficeAsync(conversion, input.MediaType, ConversionType(options.OutputType), limits.MaximumPdfBytes, ct, document.CorrelationId ?? "");
                var info = await tools.InspectAsync(archive, scratch, document.TimeZone, ct);
                var pages = info.GetProperty("pages").GetInt32();
                return Completed(new(CloudDocumentMetadataMapper.Text(metadata), archive, new(input.MediaType,
                    CloudDocumentMetadataMapper.Date(metadata, document.TimeZone), CloudDocumentMetadataMapper.Tika(metadata), null, null,
                    pages, pages, "text_extraction")), options);
            }
            byte[]? prepared = null;
            DocumentExtraction extraction;
            int count;
            if (input.MediaType == "application/pdf")
            {
                var info = await tools.InspectAsync(input.Content, scratch, document.TimeZone, ct);
                count = info.GetProperty("pages").GetInt32();
                var text = await tools.ExtractPdfTextAsync(input.Content, scratch, ct);
                var hasText = text.Trim().Length > 0 && (info.GetProperty("tagged").GetBoolean() || text.Trim().EnumerateRunes().Count() > 50);
                extraction = new(input.MediaType, null, CloudDocumentMetadataMapper.Pdf(info), count, null, null, count, "document_processing") { SourceHasText = hasText };
                var archive = DocumentExtraction.RequiresArchive(document.ArchivePolicy, extraction);
                if (options.Mode == OcrMode.Off || options.Mode == OcrMode.Auto && hasText)
                    return Completed(new(TextNormalization.Normalize(text), archive ? input.Content : null, extraction), options);
                ValidateRecognitionOptions(options);
                if (options.Mode == OcrMode.Force) prepared = await tools.RasterizeAsync(input.Content, count, scratch, ct);
            }
            else
            {
                if (options.Mode != OcrMode.Off) ValidateRecognitionOptions(options);
                var reportPath = Path.Combine(scratch, "image.json");
                var imagePixels = PixelLimit(options);
                if (!double.IsFinite(imagePixels) || imagePixels <= 0) throw Unsupported();
                await tools.RunAsync(limits.PythonExecutable, ["-I", "-B", limits.PdfAssemblyScript, "inspect-image", original, reportPath,
                    Math.Floor(imagePixels).ToString("0", CultureInfo.InvariantCulture), limits.MaximumPages.ToString(CultureInfo.InvariantCulture)], scratch, ct);
                using var report = JsonDocument.Parse(await CloudDocumentTools.ReadAsync(reportPath, 65_536, ct));
                count = report.RootElement.GetProperty("frames").GetInt32();
                extraction = new(input.MediaType, null, [], null, count, null, null, options.Mode == OcrMode.Off ? "conversion" : "ocr");
                var direct = input.MediaType is "image/jpeg" or "image/png" or "image/bmp" or "image/tiff" &&
                    report.RootElement.GetProperty("direct_eligible").GetBoolean() && input.Content.Length <= (maximumDirectBytes ?? limits.MaximumInputBytes);
                if (!direct || options.Mode == OcrMode.Off || options.ImageDpi is not null || options.Pages < count)
                {
                    var output = Path.Combine(scratch, "prepared.pdf");
                    var pixels = PixelLimit(options);
                    if (!double.IsFinite(pixels) || pixels <= 0) throw Unsupported();
                    await tools.RunAsync(limits.PythonExecutable, ["-I", "-B", limits.PdfAssemblyScript, "prepare-image", original, output, input.MediaType,
                        Math.Floor(pixels).ToString("0", CultureInfo.InvariantCulture), limits.MaximumPages.ToString(CultureInfo.InvariantCulture),
                        limits.MaximumPdfBytes.ToString(CultureInfo.InvariantCulture), options.ImageDpi?.ToString(CultureInfo.InvariantCulture) ?? "",
                        options.Mode == OcrMode.Off ? "off" : "ocr"], scratch, ct);
                    prepared = await CloudDocumentTools.ReadAsync(output, limits.MaximumPdfBytes, ct);
                    var info = await tools.InspectAsync(prepared, scratch, document.TimeZone, ct);
                    if (info.GetProperty("pages").GetInt32() != count) throw CloudDocumentTools.Invalid();
                }
                if (options.Mode == OcrMode.Off)
                    return Completed(new("", DocumentExtraction.RequiresArchive(document.ArchivePolicy, extraction) ? prepared : null, extraction), options);
            }
            var searchable = DocumentExtraction.RequiresArchive(document.ArchivePolicy, extraction);
            var analyzed = Math.Min(options.Pages ?? count, count);
            return new(new(1, Enumerable.Range(1, analyzed).ToArray(), searchable, Locale(options.Language),
                Pages: analyzed < count ? "1-" + analyzed.ToString(CultureInfo.InvariantCulture) : null, Extraction: extraction,
                OriginalInput: prepared is null, OutputType: options.OutputType), prepared, null);
        }, ct);
    }

    private async Task<OcrResult> PrepareMailAsync(OcrInput input, OcrOptions options, string original, string scratch,
        CloudDocumentTools tools, DocumentDependencies dependencies, CancellationToken ct)
    {
        if (!options.ProduceArchive) throw Unsupported();
        var document = options.Document!;
        var mail = await tools.HelperAsync("extract", original, input.MediaType, scratch, document.TimeZone, ct);
        var html = mail.GetProperty("html_content").GetString()!;
        var text = mail.GetProperty("text_prefix").GetString()!;
        if (html.Length > 0)
        {
            var extracted = await dependencies.ExtractAsync(Encoding.UTF8.GetBytes(html), "text/html", "body.html", DependencyLimit, ct, document.CorrelationId ?? "");
            text += "HTML content: " + Regex.Replace(CloudDocumentMetadataMapper.Text(extracted), @"\s+", " ", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Trim();
        }
        text += "\n\n" + mail.GetProperty("plain_text").GetString();
        var headers = await dependencies.ConvertHtmlAsync(await CloudDocumentTools.ReadAsync(Path.Combine(scratch, "headers.html"), DependencyLimit, ct), [],
            ConversionType(options.OutputType), limits.MaximumPdfBytes, ct, document.CorrelationId ?? "");
        IReadOnlyList<byte[]> parts = [headers];
        if (html.Length > 0)
        {
            var resources = new List<(string, byte[], string)>();
            foreach (var item in mail.GetProperty("resources").EnumerateArray())
            {
                var name = item.GetString()!;
                if (!Regex.IsMatch(name, "\\Ainline-resource-[0-9]+\\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) throw CloudDocumentTools.Invalid();
                resources.Add((name, await CloudDocumentTools.ReadAsync(Path.Combine(scratch, name), limits.MaximumInputBytes, ct), "application/octet-stream"));
            }
            var body = await dependencies.ConvertHtmlAsync(await CloudDocumentTools.ReadAsync(Path.Combine(scratch, "body.html"), DependencyLimit, ct), resources,
                ConversionType(options.OutputType), limits.MaximumPdfBytes, ct, document.CorrelationId ?? "");
            parts = document.MailLayout switch { 2 => [body, headers], 3 => [body], 4 => [headers], _ => [headers, body] };
        }
        var archive = parts.Count == 1 ? parts[0] : await dependencies.MergeAsync(parts, ConversionType(options.OutputType), limits.MaximumPdfBytes, ct, document.CorrelationId ?? "");
        var info = await tools.InspectAsync(archive, scratch, document.TimeZone, ct);
        var pages = info.GetProperty("pages").GetInt32();
        return new(text, archive, new(input.MediaType, CloudDocumentMetadataMapper.Date(mail, document.TimeZone),
            CloudDocumentMetadataMapper.Pdf(mail), null, null, pages, pages, "text_extraction"));
    }

    private int DependencyLimit => (int)Math.Min(int.MaxValue, (long)limits.MaximumInputBytes * 2 + limits.MaximumTextBytes + OcrProtocol.MaximumEventBytes);
    private double PixelLimit(OcrOptions options) => options.MaxImagePixels is > 0
        ? Math.Min(limits.MaximumDecodedPixels, options.MaxImagePixels.Value) : limits.MaximumDecodedPixels;

    private static void ValidateRecognitionOptions(OcrOptions options)
    {
        if (options.Mode == OcrMode.Redo)
            throw new OcrProcessingException("unsupported_profile", "OCR_CLOUD_REDO_UNSUPPORTED", false);
        if (options.Rotate || options.Deskew || options.Clean != OcrClean.None || options.ColorConversionStrategy != "RGB")
            throw new OcrProcessingException("unsupported_profile", "OCR_CLOUD_TRANSFORM_UNSUPPORTED", false);
    }
    private static CloudPreparedDocument Completed(OcrResult result, OcrOptions options) =>
        new(new(1, [], result.Archive is not null, Extraction: result.Extraction, OutputType: options.OutputType), null, result);
    private static string ConversionType(string output) => output is "pdf" or "pdfa" or "pdfa-1" or "pdfa-2" or "pdfa-3" ? "pdf" : throw Unsupported();

    public static string? Locale(string language)
    {
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal) { ["eng"] = "en", ["spa"] = "es", ["fra"] = "fr",
            ["deu"] = "de", ["ita"] = "it", ["por"] = "pt", ["nld"] = "nl", ["ara"] = "ar", ["rus"] = "ru",
            ["jpn"] = "ja", ["kor"] = "ko", ["chi_sim"] = "zh-Hans", ["chi_tra"] = "zh-Hant" };
        var requested = language.Split('+');
        if (requested.Length == 0 || requested.Any(value => !mapping.ContainsKey(value))) throw Unsupported();
        return requested.Length == 1 ? mapping[requested[0]] : null;
    }

    private static OcrProcessingException Unsupported() => new("unsupported_profile", "OCR_CLOUD_OPTION_UNQUALIFIED", false);
}
