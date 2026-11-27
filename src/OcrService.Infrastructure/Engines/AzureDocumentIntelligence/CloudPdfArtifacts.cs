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
/// <param name="options">Provider-neutral document limits and dedicated conversion/extraction dependencies.</param>
/// <param name="tools">Bounded document utilities that do not initialize a local OCR engine.</param>
/// <param name="dependencies">Dedicated bounded extraction and conversion adapters.</param>
public sealed class CloudPdfArtifacts(DocumentProcessingOptions options, CloudDocumentTools tools, DocumentDependencies dependencies)
{
    /// <summary>Preserves unselected original pages and their text when recognition covers only a leading page range.</summary>
    /// <param name="result">Extracted text, optional archive bytes and document-extraction evidence.</param>
    /// <param name="originalPdf">Held original or prepared PDF whose unselected tail must be preserved.</param>
    /// <param name="analyzed">Count of leading pages included in remote recognition.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding validated text, optional archive bytes and available extraction evidence; no canonical document is applied.</returns>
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

    /// <summary>Requires a supported output type and an available PDF/A validator before qualifying that archive intent.</summary>
    /// <param name="requested">Saved effective OCR and document options.</param>
    public void ValidateIntent(OcrOptions requested)
    {
        if (requested.OutputType is not ("pdf" or "pdfa" or "pdfa-1" or "pdfa-2" or "pdfa-3") ||
            requested.OutputType != "pdf" && (!Path.IsPathFullyQualified(options.PdfAValidatorExecutable) || !File.Exists(options.PdfAValidatorExecutable)))
            throw new OcrProcessingException("unsupported_profile", "OCR_CLOUD_PDFA_UNQUALIFIED", false);
    }

    /// <summary>Checks extraction, archive policy and page counts, performs required PDF/A conversion/validation and compares searchable text.</summary>
    /// <remarks>A downloaded PDF is not yet a qualified result. This stage verifies real bytes independently of Azure and returns them to the shared artifact/outbox pipeline. It does not publish events, clean durable checkpoints or apply canonical document state.</remarks>
    /// <param name="result">Extracted text, optional archive bytes and document-extraction evidence.</param>
    /// <param name="requested">Saved effective OCR and document options.</param>
    /// <param name="recognized">Whether final searchable text must match recognized output.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding validated text, optional archive bytes and available extraction evidence; no canonical document is applied.</returns>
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
                // Removes whitespace solely for comparing archive text with the recognized result.
                static string Compact(string value) => Regex.Replace(value, @"\s+", "", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                if (Compact(text) != Compact(result.Text)) throw CloudDocumentTools.Invalid();
            }
            return ValidateExtraction(result with { Archive = archive, Extraction = result.Extraction with { RenditionPageCount = expected,
                ArchiveMetadata = CloudDocumentMetadataMapper.Pdf(info) } });
        }, ct);

    /// <summary>Validates bounded extraction evidence against the document contract and archive presence.</summary>
    /// <param name="result">Extracted text, optional archive bytes and document-extraction evidence.</param>
    /// <returns>Validated text, optional archive bytes and available extraction evidence; no canonical document is applied.</returns>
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
