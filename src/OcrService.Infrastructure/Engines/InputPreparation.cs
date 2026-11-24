using System.Globalization;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;

namespace OcrService.Infrastructure.Engines;

public sealed class InputPreparation
{
    private readonly IReadOnlyDictionary<string, IOcrInputPreparation> preparations;

    public InputPreparation(IEnumerable<IOcrInputPreparation> implementations)
    {
        var registered = new Dictionary<string, IOcrInputPreparation>(StringComparer.Ordinal);
        foreach (var implementation in implementations)
            foreach (var mediaType in implementation.MediaTypes)
                if (!registered.TryAdd(mediaType, implementation))
                    throw new ArgumentException("Duplicate input preparation capability.", nameof(implementations));
        preparations = registered;
    }

    public IReadOnlyCollection<string> MediaTypes => preparations.Keys.ToArray();
    public bool Supports(string mediaType) => preparations.ContainsKey(mediaType);

    public Task<PreparedOcrInput> PrepareAsync(OcrInput input, OcrOptions options, string scratch, CancellationToken ct) =>
        preparations.TryGetValue(input.MediaType, out var preparation)
            ? preparation.PrepareAsync(input, options, scratch, ct)
            : Task.FromException<PreparedOcrInput>(new OcrProcessingException("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false));
}

public sealed class PdfInputPreparation : IOcrInputPreparation
{
    public IReadOnlyCollection<string> MediaTypes { get; } = ["application/pdf"];

    public async Task<PreparedOcrInput> PrepareAsync(OcrInput input, OcrOptions options, string scratch, CancellationToken ct)
    {
        var source = Path.Combine(scratch, "input.pdf");
        await File.WriteAllBytesAsync(source, input.Content, ct);
        return new(source);
    }
}

public sealed class ImageInputPreparation(EngineOptions settings, EngineProcessRunner runner) : IOcrInputPreparation
{
    public IReadOnlyCollection<string> MediaTypes { get; } = ["image/jpeg"];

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
