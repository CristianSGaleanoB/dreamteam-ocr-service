namespace OcrService.Infrastructure.Engines;

public static class DocumentFormats
{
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

    public static bool IsText(string media) => media is "text/plain" or "text/csv" or "application/csv" or "text/markdown";
    public static bool IsImage(string media) => media.StartsWith("image/", StringComparison.Ordinal) && Extensions.ContainsKey(media);
}
