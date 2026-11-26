using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OcrService.Application.Engines;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

public sealed record AzureReadResult(string Text, IReadOnlyList<int> PageNumbers);

/// <summary>Recognition evidence only; searchable/PDF-A artifacts require independent qualification.</summary>
public sealed class AzureResultMapper
{
    private readonly int maximumJsonBytes;
    private readonly int maximumTextBytes;
    public AzureResultMapper(int maximumJsonBytes, int maximumTextBytes)
    {
        if (maximumJsonBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumJsonBytes));
        if (maximumTextBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumTextBytes));
        this.maximumJsonBytes = maximumJsonBytes; this.maximumTextBytes = maximumTextBytes;
    }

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

    private static bool UniqueObject(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == value.EnumerateObject().Count();
    private static OcrProcessingException Invalid() => new("processing_failed", "OCR_AZURE_INVALID_RESULT", false);
}
