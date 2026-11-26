using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using System.Text.Json;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

/// <summary>Qualifies real document bytes independently of the recognizer and local OCR engines.</summary>
public sealed class CloudPdfArtifacts(DocumentProcessingOptions options, CloudDocumentTools tools, DocumentDependencies dependencies)
{
    public Task<OcrResult> CompleteSelectionAsync(OcrResult result, byte[] originalPdf, int analyzed, CancellationToken ct) =>
        tools.InScratchAsync(async scratch =>
        {
            var info = await tools.InspectAsync(originalPdf, scratch, "UTC", ct);
            if (info.GetProperty("pages").GetInt32() <= analyzed) return result;
            var remaining = TextNormalization.Normalize(await tools.ExtractPdfTextAsync(originalPdf, scratch, ct, analyzed + 1));
            var completeText = TextNormalization.Normalize(result.Text + "\n" + remaining);
            byte[]? archive = null;
            if (result.Archive is not null)
            {
                var originalPath = Path.Combine(scratch, "selection-source.pdf");
                var recognizedPath = Path.Combine(scratch, "selection-recognized.pdf");
                var output = Path.Combine(scratch, "selection-complete.pdf");
                await File.WriteAllBytesAsync(originalPath, originalPdf, ct);
                await File.WriteAllBytesAsync(recognizedPath, result.Archive, ct);
                await tools.RunAsync(options.PythonExecutable, ["-I", "-B", options.PdfAssemblyScript, "merge-selection", originalPath,
                    recognizedPath, output, analyzed.ToString(System.Globalization.CultureInfo.InvariantCulture)], scratch, ct);
                archive = await CloudDocumentTools.ReadAsync(output, options.MaximumPdfBytes, ct);
            }
            return result with { Text = completeText, Archive = archive };
        }, ct);

    public void ValidateIntent(OcrOptions requested)
    {
        if (requested.OutputType is not ("pdf" or "pdfa" or "pdfa-1" or "pdfa-2" or "pdfa-3") ||
            requested.OutputType != "pdf" && (!Path.IsPathFullyQualified(options.PdfAValidatorExecutable) || !File.Exists(options.PdfAValidatorExecutable)))
            throw new OcrProcessingException("unsupported_profile", "OCR_CLOUD_PDFA_UNQUALIFIED", false);
    }

    public Task<OcrResult> FinalizeAsync(OcrResult result, OcrOptions requested, bool recognized, CancellationToken ct) =>
        tools.InScratchAsync(async scratch =>
        {
            if (result.Extraction is null || result.Text is null || result.Text.Contains('\0') ||
                new UTF8Encoding(false, true).GetByteCount(result.Text) > options.MaximumTextBytes) throw CloudDocumentTools.Invalid();
            var required = DocumentExtraction.RequiresArchive(requested.Document!.ArchivePolicy, result.Extraction);
            if (required && result.Archive is not { Length: > 0 }) throw CloudDocumentTools.Invalid();
            if (!required && result.Archive is not null) throw CloudDocumentTools.Invalid();
            if (result.Archive is null) return ValidateExtraction(result);
            var archive = result.Archive;
            var info = await tools.InspectAsync(archive, scratch, requested.Document.TimeZone, ct);
            var expected = result.Extraction.SourcePageCount ?? result.Extraction.SourceFrameCount ?? result.Extraction.RenditionPageCount;
            if (expected is null || expected != info.GetProperty("pages").GetInt32()) throw CloudDocumentTools.Invalid();
            if (requested.OutputType != "pdf")
            {
                ValidateIntent(requested);
                archive = await dependencies.ConvertPdfAsync(archive, requested.OutputType, options.MaximumPdfBytes, ct,
                    requested.Document.CorrelationId ?? "");
                info = await tools.InspectAsync(archive, scratch, requested.Document.TimeZone, ct);
                if (info.GetProperty("pages").GetInt32() != expected) throw CloudDocumentTools.Invalid();
                var path = Path.Combine(scratch, "pdfa.pdf");
                await File.WriteAllBytesAsync(path, archive, ct);
                var report = await tools.CaptureAsync(options.PdfAValidatorExecutable, ["--format", "xml", "--flavour",
                    requested.OutputType == "pdfa-3" ? "3b" : requested.OutputType == "pdfa-1" ? "1b" : "2b", path], scratch, ct);
                var bytes = Encoding.UTF8.GetBytes(report);
                using var reader = XmlReader.Create(new MemoryStream(bytes), new XmlReaderSettings
                    { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1_048_576 });
                var validation = XDocument.Load(reader).Descendants().Where(e => e.Name.LocalName == "validationReport").ToArray();
                if (validation.Length != 1 || (string?)validation[0].Attribute("isCompliant") != "true") throw CloudDocumentTools.Invalid();
            }
            if (recognized)
            {
                var text = await tools.ExtractPdfTextAsync(archive, scratch, ct);
                static string Compact(string value) => Regex.Replace(value, @"\s+", "", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                if (Compact(text) != Compact(result.Text)) throw CloudDocumentTools.Invalid();
            }
            return ValidateExtraction(result with { Archive = archive, Extraction = result.Extraction with { RenditionPageCount = expected,
                ArchiveMetadata = CloudDocumentMetadataMapper.Pdf(info) } });
        }, ct);

    private static OcrResult ValidateExtraction(OcrResult result)
    {
        if (result.Extraction is not { SourceMediaType: not null, Metadata: not null, ArchiveMetadata: not null } extraction ||
            extraction.Metadata.Concat(extraction.ArchiveMetadata).Any(entry => entry is null)) throw CloudDocumentTools.Invalid();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result.Extraction);
        if (bytes.Length > OcrProtocol.MaximumEventBytes / 2) throw CloudDocumentTools.Invalid();
        using var parsed = JsonDocument.Parse(bytes);
        try { _ = DocumentExtraction.Read(parsed.RootElement, result.Archive is not null); }
        catch (ContractException) { throw CloudDocumentTools.Invalid(); }
        return result;
    }
}
