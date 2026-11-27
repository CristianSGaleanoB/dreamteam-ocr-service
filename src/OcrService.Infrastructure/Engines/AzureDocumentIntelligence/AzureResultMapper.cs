using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OcrService.Application.Engines;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

/// <summary>Normalized recognition text and the exact analyzed-page identities validated against preparation.</summary>
/// <param name="Text">Recognized or extracted text.</param>
/// <param name="PageNumbers">Exact analyzed page identities validated against preparation.</param>
public sealed record AzureReadResult(string Text, IReadOnlyList<int> PageNumbers);

/// <summary>Recognition evidence only; searchable/PDF-A artifacts require independent qualification.</summary>
public sealed class AzureResultMapper
{
    /// <summary>Upper bound on the complete recognition JSON response.</summary>
    private readonly int maximumJsonBytes;
    /// <summary>Upper bound on UTF-8 content before and after normalization.</summary>
    private readonly int maximumTextBytes;
    /// <summary>Requires positive response and text limits before recognition mapping.</summary>
    /// <param name="maximumJsonBytes">Maximum recognition response size, in bytes.</param>
    /// <param name="maximumTextBytes">Maximum UTF-8 result text size, in bytes.</param>
    public AzureResultMapper(int maximumJsonBytes, int maximumTextBytes)
    {
        if (maximumJsonBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumJsonBytes));
        if (maximumTextBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumTextBytes));
        this.maximumJsonBytes = maximumJsonBytes; this.maximumTextBytes = maximumTextBytes;
    }

    /// <summary>Validates response status, model, API and exact ordered page set, then normalizes bounded text.</summary>
    /// <param name="json">Bounded external or helper JSON to validate.</param>
    /// <param name="expectedPages">Exact positive ordered page set established by preparation.</param>
    /// <returns>Normalized bounded recognition text and the exact verified analyzed-page set.</returns>
    public AzureReadResult MapReadResult(ReadOnlyMemory<byte> json, IReadOnlyList<int> expectedPages)
    {
        ArgumentNullException.ThrowIfNull(expectedPages);
        var expected = expectedPages.ToArray();
        if (expected.Length == 0 || expected.Any(p => p <= 0) || !expected.SequenceEqual(expected.Distinct().Order()))
            throw new ArgumentException("Preparation must establish the exact positive ordered analyzed-page set.", nameof(expectedPages));
        if (json.IsEmpty || json.Length > maximumJsonBytes) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!UniqueObject(root) || root.GetProperty("status").GetString() != "succeeded") throw Invalid();
            var result = root.GetProperty("analyzeResult");
            if (!UniqueObject(result) || result.GetProperty("modelId").GetString() != "prebuilt-read" ||
                result.GetProperty("apiVersion").GetString() != "2024-11-30") throw Invalid();
            var content = result.GetProperty("content"); var pages = result.GetProperty("pages");
            if (content.ValueKind != JsonValueKind.String || pages.ValueKind != JsonValueKind.Array || pages.GetArrayLength() != expected.Length)
                throw Invalid();
            var index = 0;
            foreach (var page in pages.EnumerateArray())
                if (!UniqueObject(page) || page.GetProperty("pageNumber").GetInt32() != expected[index++]) throw Invalid();
            var text = content.GetString()!;
            var utf8 = new UTF8Encoding(false, true);
            if (utf8.GetByteCount(text) > maximumTextBytes) throw Invalid();
            var normalized = TextNormalization.Normalize(text);
            if (utf8.GetByteCount(normalized) > maximumTextBytes) throw Invalid();
            return new(normalized, Array.AsReadOnly(expected));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or
            FormatException or OverflowException or EncoderFallbackException or RegexMatchTimeoutException)
        { throw Invalid(); }
    }

    /// <summary>Rejects non-object JSON values and duplicate property names at the inspected boundary.</summary>
    /// <param name="value">JSON object to inspect for duplicate property names.</param>
    /// <returns>True only for an object without duplicate property names.</returns>
    private static bool UniqueObject(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == value.EnumerateObject().Count();
    /// <summary>Creates the stable non-retryable invalid-recognition-result failure.</summary>
    /// <returns>A stable safe processing failure without untrusted response content.</returns>
    private static OcrProcessingException Invalid() => new("processing_failed", "OCR_AZURE_INVALID_RESULT", false);
}
