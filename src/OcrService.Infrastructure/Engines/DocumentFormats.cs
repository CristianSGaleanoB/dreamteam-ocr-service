namespace OcrService.Infrastructure.Engines;

/// <summary>Closed source-media dispatch table shared by independent document-processing routes.</summary>
public static class DocumentFormats
{
    /// <summary>Canonical scratch extensions for supported media identities; not an end-to-end compatibility guarantee.</summary>
    public static IReadOnlyDictionary<string, string> Extensions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["application/pdf"] = ".pdf", ["image/jpeg"] = ".jpg", ["image/png"] = ".png",
        ["image/tiff"] = ".tif", ["image/gif"] = ".gif", ["image/bmp"] = ".bmp",
        ["image/webp"] = ".webp", ["image/heic"] = ".heic", ["text/plain"] = ".txt",
        ["text/csv"] = ".csv", ["application/csv"] = ".csv", ["text/markdown"] = ".md",
        ["message/rfc822"] = ".eml", ["application/msword"] = ".doc",
        ["application/vnd.openxmlformats-officedocument.wordprocessingml.document"] = ".docx",
        ["application/vnd.ms-excel"] = ".xls",
        ["application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"] = ".xlsx",
        ["application/vnd.ms-powerpoint"] = ".ppt",
        ["application/vnd.openxmlformats-officedocument.presentationml.presentation"] = ".pptx",
        ["application/vnd.openxmlformats-officedocument.presentationml.slideshow"] = ".ppsx",
        ["application/vnd.oasis.opendocument.presentation"] = ".odp",
        ["application/vnd.oasis.opendocument.spreadsheet"] = ".ods",
        ["application/vnd.oasis.opendocument.text"] = ".odt",
        ["application/vnd.oasis.opendocument.graphics"] = ".odg", ["text/rtf"] = ".rtf"
    };

    /// <summary>Identifies source-text media whose whitespace must survive extraction.</summary>
    /// <param name="media">Declared original media identity.</param>
    /// <returns>True for the supported source-text media set.</returns>
    public static bool IsText(string media) => media is "text/plain" or "text/csv" or "application/csv" or "text/markdown";
    /// <summary>Requires an image media identity present in the supported format table.</summary>
    /// <param name="media">Declared original media identity.</param>
    /// <returns>True for a supported image media identity.</returns>
    public static bool IsImage(string media) => media.StartsWith("image/", StringComparison.Ordinal) && Extensions.ContainsKey(media);
}
