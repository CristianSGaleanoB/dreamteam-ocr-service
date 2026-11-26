using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

public static class CloudDocumentMetadataMapper
{
    public static IReadOnlyList<DocumentMetadata> Pdf(JsonElement value) =>
        value.GetProperty("metadata").Deserialize<DocumentMetadata[]>() ?? throw CloudDocumentTools.Invalid();

    public static string Text(JsonElement value) => !value.TryGetProperty("X-TIKA:content", out var text) || text.ValueKind == JsonValueKind.Null
        ? "" : text.ValueKind == JsonValueKind.String ? text.GetString()!.Trim() : throw CloudDocumentTools.Invalid();

    public static IReadOnlyList<DocumentMetadata> Tika(JsonElement value) => value.EnumerateObject()
        .Where(property => property.Name != "X-TIKA:content")
        .Select(property => new DocumentMetadata("", "", property.Name, property.Value.ValueKind == JsonValueKind.Array
            ? property.Value.GetRawText() : property.Value.ToString())).ToArray();

    public static string? Date(JsonElement value, string zone)
    {
        foreach (var name in new[] { "dcterms:created", "Creation-Date", "meta:creation-date", "created", "date" })
            if (value.TryGetProperty(name, out var date) && date.ValueKind != JsonValueKind.Null &&
                (date.ValueKind != JsonValueKind.Array || date.GetArrayLength() > 0))
                return NormalizeDate(date.ValueKind == JsonValueKind.Array ? date[0].ToString() : date.ToString(), zone);
        return null;
    }

    private static string? NormalizeDate(string value, string zone)
    {
        if (Regex.IsMatch(value, "(?:Z|[+-][0-9]{2}:[0-9]{2})$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var offset)) return offset.ToString("O", CultureInfo.InvariantCulture);
        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified),
            TimeZoneInfo.FindSystemTimeZoneById(zone).GetUtcOffset(local)).ToString("O", CultureInfo.InvariantCulture);
    }
}
