using System.Globalization;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;

namespace OcrService.Infrastructure.Engines;

/// <summary>Dispatches original media identities to uniquely registered private PDF preparation adapters.</summary>
public sealed class InputPreparation
{
    /// <summary>Ordinal media-to-preparation map; duplicate capabilities are rejected.</summary>
    private readonly IReadOnlyDictionary<string, IOcrInputPreparation> preparations;

    /// <summary>Builds the media dispatch map and rejects ambiguous registrations.</summary>
    /// <param name="implementations">Preparation adapters whose declared media identities must be unique.</param>
    public InputPreparation(IEnumerable<IOcrInputPreparation> implementations)
    {
        var registered = new Dictionary<string, IOcrInputPreparation>(StringComparer.Ordinal);
        foreach (var implementation in implementations)
            foreach (var mediaType in implementation.MediaTypes)
                if (!registered.TryAdd(mediaType, implementation))
                    throw new ArgumentException("Duplicate input preparation capability.", nameof(implementations));
        preparations = registered;
    }

    /// <summary>Exact media identities registered for private rendition preparation.</summary>
    public IReadOnlyCollection<string> MediaTypes => preparations.Keys.ToArray();
    /// <summary>Reports whether a preparation adapter exists for the declared media.</summary>
    /// <param name="mediaType">Declared media identity used for format dispatch.</param>
    /// <returns>True when the media type has a registered preparation adapter.</returns>
    public bool Supports(string mediaType) => preparations.ContainsKey(mediaType);

    /// <summary>Dispatches to the matching preparation adapter or fails with unsupported-profile classification.</summary>
    /// <param name="input">Original document bytes and their declared media type.</param>
    /// <param name="options">Saved effective recognition, image-processing and document-output options.</param>
    /// <param name="scratch">Caller-owned private processing workspace.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the private prepared PDF path; its workspace remains caller-owned.</returns>
    public Task<PreparedOcrInput> PrepareAsync(OcrInput input, OcrOptions options, string scratch, CancellationToken ct) =>
        preparations.TryGetValue(input.MediaType, out var preparation)
            ? preparation.PrepareAsync(input, options, scratch, ct)
            : Task.FromException<PreparedOcrInput>(new OcrProcessingException("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false));
}

/// <summary>Stages original PDF bytes in the caller's workspace without conversion.</summary>
public sealed class PdfInputPreparation : IOcrInputPreparation
{
    /// <summary>The PDF media identity handled by this staging adapter.</summary>
    public IReadOnlyCollection<string> MediaTypes { get; } = ["application/pdf"];

    /// <summary>Writes original PDF bytes to the private input path and returns its rendition descriptor.</summary>
    /// <param name="input">Original document bytes and their declared media type.</param>
    /// <param name="options">Saved effective recognition, image-processing and document-output options.</param>
    /// <param name="scratch">Caller-owned private processing workspace.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the private prepared PDF path; its workspace remains caller-owned.</returns>
    public async Task<PreparedOcrInput> PrepareAsync(OcrInput input, OcrOptions options, string scratch, CancellationToken ct)
    {
        var source = Path.Combine(scratch, "input.pdf");
        await File.WriteAllBytesAsync(source, input.Content, ct);
        return new(source);
    }
}

/// <summary>Converts the supported single JPEG input through the bounded local preparation helper.</summary>
/// <param name="settings">Local image-preparation utility locations and finite decoding/output limits.</param>
/// <param name="runner">Bounded external-process execution boundary.</param>
public sealed class ImageInputPreparation(EngineOptions settings, EngineProcessRunner runner) : IOcrInputPreparation
{
    /// <summary>The single-image media identity supported by this adapter.</summary>
    public IReadOnlyCollection<string> MediaTypes { get; } = ["image/jpeg"];

    /// <summary>Runs bounded image-to-PDF preparation and checks output existence, link status and byte length.</summary>
    /// <param name="input">Original document bytes and their declared media type.</param>
    /// <param name="options">Saved effective recognition, image-processing and document-output options.</param>
    /// <param name="scratch">Caller-owned private processing workspace.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the private prepared PDF path; its workspace remains caller-owned.</returns>
    public async Task<PreparedOcrInput> PrepareAsync(OcrInput input, OcrOptions options, string scratch, CancellationToken ct)
    {
        var original = Path.Combine(scratch, "original-image");
        var output = Path.Combine(scratch, "prepared.pdf");
        await File.WriteAllBytesAsync(original, input.Content, ct);
        var maximumPixels = options.MaxImagePixels is double requested
            ? Math.Min(settings.MaximumDecodedPixels, requested) : settings.MaximumDecodedPixels;
        var result = await runner.RunAsync(settings.PreparationExecutable,
            ["-I", "-B", settings.PreparationScript, original, output, input.MediaType,
             Math.Floor(maximumPixels).ToString("0", CultureInfo.InvariantCulture), settings.MaximumPages.ToString(CultureInfo.InvariantCulture),
             settings.MaximumPdfBytes.ToString(CultureInfo.InvariantCulture), options.ImageDpi?.ToString(CultureInfo.InvariantCulture) ?? "",
             options.Mode == OcrMode.Off ? "off" : "ocr"], scratch, ct);
        if (result.ExitCode != 0)
            throw result.ExitCode switch
            {
                2 or 4 => new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false),
                3 => new OcrProcessingException("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false),
                6 => new OcrProcessingException("processing_failed", "OCR_ENGINE_UNAVAILABLE", true),
                _ => new OcrProcessingException("processing_failed", "OCR_ENGINE_FAILED", false)
            };
        var file = new FileInfo(output);
        if (!file.Exists || file.LinkTarget is not null || file.Length < 8 || file.Length > settings.MaximumPdfBytes)
            throw new OcrProcessingException("processing_failed", "OCR_INVALID_OUTPUT", false);
        return new(output);
    }
}
