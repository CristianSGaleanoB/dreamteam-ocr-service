using System.Text;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

public sealed partial class CloudDocumentPreparation
{
    private readonly DocumentProcessingOptions limits;

    public CloudDocumentPreparation(DocumentProcessingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.IsValid()) throw new ArgumentException("Invalid document processing limits.", nameof(options));
        limits = options;
    }

    /// <summary>Source-text extraction needs neither recognition nor a rendition. Other families have separate preparation stages.</summary>
    public OcrResult PrepareText(OcrInput input, OcrOptions options)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(options);
        if (!DocumentFormats.IsText(input.MediaType) || options.ProduceArchive)
            throw new OcrProcessingException("unsupported_profile", "OCR_CLOUD_UNSUPPORTED", false);
        if (input.Content is null || input.Content.Length < 1 || input.Content.Length > limits.MaximumInputBytes)
            throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false);
        MultiformatInputValidation.Validate(input.MediaType, input.Content);
        // Decode preserves source-text whitespace and removes NULs; OCR normalization would change this route's semantics.
        var text = TextNormalization.Decode(input.Content);
        if (new UTF8Encoding(false, true).GetByteCount(text) > limits.MaximumTextBytes)
            throw new OcrProcessingException("processing_failed", "OCR_INVALID_OUTPUT", false);
        return new(text, null, new(input.MediaType, null, [], null, null, null, null, "text_extraction"));
    }
}
