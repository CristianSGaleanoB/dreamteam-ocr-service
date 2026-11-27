using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

/// <summary>Maps service-owned PDF/helper and Tika metadata into extraction evidence without acquiring legacy document authority.</summary>
public static class CloudDocumentMetadataMapper
{
    /// <summary>Reads structured metadata from the bounded document-helper report.</summary>
    /// <param name="value">Bounded helper report containing structured source metadata.</param>
    /// <returns>Source metadata entries separate from canonical document ownership.</returns>
    public static IReadOnlyList<DocumentMetadata> Pdf(JsonElement value) =>
        value.GetProperty("metadata").Deserialize<DocumentMetadata[]>() ?? throw CloudDocumentTools.Invalid();

    /// <summary>Reads optional Tika text, treating missing/null content as empty and rejecting non-string content.</summary>
    /// <param name="value">Validated Tika text/metadata object.</param>
    /// <returns>The optional string field or extracted text; invalid shape follows this adapter's rejection policy.</returns>
    public static string Text(JsonElement value) => !value.TryGetProperty("X-TIKA:content", out var text) || text.ValueKind == JsonValueKind.Null
        ? "" : text.ValueKind == JsonValueKind.String ? text.GetString()!.Trim() : throw CloudDocumentTools.Invalid();

    /// <summary>Maps non-content Tika properties to document metadata, preserving array representations.</summary>
    /// <param name="value">Validated Tika object whose non-content fields become metadata.</param>
    /// <returns>Source metadata entries separate from canonical document ownership.</returns>
    public static IReadOnlyList<DocumentMetadata> Tika(JsonElement value) => value.EnumerateObject()
        .Where(property => property.Name != "X-TIKA:content")
        .Select(property => new DocumentMetadata("", "", property.Name, property.Value.ValueKind == JsonValueKind.Array
            ? property.Value.GetRawText() : property.Value.ToString())).ToArray();

    /// <summary>Selects the first supported source date and applies the requested time zone when needed.</summary>
    /// <param name="value">Source metadata object containing supported creation-date fields.</param>
    /// <param name="zone">Time zone applied to source dates lacking offsets.</param>
    /// <returns>The first supported normalized source date, or null when absent/unparseable.</returns>
    public static string? Date(JsonElement value, string zone)
    {
        foreach (var name in new[] { "dcterms:created", "Creation-Date", "meta:creation-date", "created", "date" })
            if (value.TryGetProperty(name, out var date) && date.ValueKind != JsonValueKind.Null &&
                (date.ValueKind != JsonValueKind.Array || date.GetArrayLength() > 0))
                return NormalizeDate(date.ValueKind == JsonValueKind.Array ? date[0].ToString() : date.ToString(), zone);
        return null;
    }

    /// <summary>Preserves explicit offsets or interprets a parseable local date in the supplied time zone.</summary>
    /// <param name="value">Source date string with an explicit offset or a local date/time.</param>
    /// <param name="zone">Time zone applied to source dates lacking offsets.</param>
    /// <returns>A parseable offset-bearing date string, or null when source date parsing fails.</returns>
    private static string? NormalizeDate(string value, string zone)
    {
        if (Regex.IsMatch(value, "(?:Z|[+-][0-9]{2}:[0-9]{2})$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var offset)) return offset.ToString("O", CultureInfo.InvariantCulture);
        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified),
            TimeZoneInfo.FindSystemTimeZoneById(zone).GetUtcOffset(local)).ToString("O", CultureInfo.InvariantCulture);
    }
}
