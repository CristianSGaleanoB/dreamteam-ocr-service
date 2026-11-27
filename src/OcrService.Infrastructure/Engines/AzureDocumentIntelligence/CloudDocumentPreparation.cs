using System.Text;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

/// <summary>Prepares service-owned cloud inputs and extraction evidence independently of local OCR initialization.</summary>
public sealed partial class CloudDocumentPreparation
{
    /// <summary>Finite document input, output and decoded-raster limits.</summary>
    private readonly DocumentProcessingOptions limits;

    /// <summary>Requires finite input and text limits for independent document preparation.</summary>
    /// <param name="options">Provider-neutral document limits and dedicated conversion/extraction dependencies.</param>
    public CloudDocumentPreparation(DocumentProcessingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.IsValid()) throw new ArgumentException("Invalid document processing limits.", nameof(options));
        limits = options;
    }

    /// <summary>Source-text extraction needs neither recognition nor a rendition. Other families have separate preparation stages.</summary>
    /// <param name="input">Original document bytes and their declared media type.</param>
    /// <param name="options">Saved effective recognition, image-processing and document-output options.</param>
    /// <returns>Validated text, optional archive bytes and available extraction evidence; no canonical document is applied.</returns>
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
