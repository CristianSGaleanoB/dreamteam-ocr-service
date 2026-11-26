using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OcrService.Application.Engines;

namespace OcrService.Infrastructure.Engines;

public sealed class DocumentDependencies(HttpClient tika, HttpClient gotenberg)
{
    public async Task<JsonElement> ExtractAsync(byte[] input, string media, string fileName, int maximum, CancellationToken ct, string correlationId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "rmeta/text");
        AddCorrelation(request, correlationId);
        request.Content = new ByteArrayContent(input);
        request.Content.Headers.ContentType = new(media);
        request.Headers.Accept.Add(new("application/json"));
        request.Headers.TryAddWithoutValidation("X-Tika-OCRskipOcr", "true");
        request.Headers.TryAddWithoutValidation("X-Tika-PDFOcrStrategy", "no_ocr");
        request.Content.Headers.ContentDisposition = new("attachment") { FileNameStar = fileName };
        var bytes = await Send(tika, request, maximum, ct);
        try
        {
            using var parsed = JsonDocument.Parse(bytes);
            if (parsed.RootElement.ValueKind != JsonValueKind.Array || parsed.RootElement.GetArrayLength() < 1)
                throw Invalid();
            foreach (var item in parsed.RootElement.EnumerateArray())
                if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Any(property =>
                        property.Name.StartsWith("X-TIKA:EXCEPTION", StringComparison.Ordinal) ||
                        property.Name == "X-TIKA:write_limit_reached" && property.Value.ToString() != "false"))
                    throw Invalid();
            ValidateDetectedMedia(parsed.RootElement[0], media);
            return parsed.RootElement[0].Clone();
        }
        catch (JsonException error) { throw new OcrProcessingException("processing_failed", "OCR_INVALID_OUTPUT", false, error); }
    }

    public Task<byte[]> ConvertOfficeAsync(byte[] input, string media, string outputType, int maximum, CancellationToken ct, string correlationId) =>
        Convert("forms/libreoffice/convert", [("document" + DocumentFormats.Extensions[media], input, media)],
            new Dictionary<string, string> { ["updateIndexes"] = "false" }, outputType, maximum, ct, correlationId);

    public Task<byte[]> ConvertHtmlAsync(byte[] html, IReadOnlyList<(string Name, byte[] Content, string Media)> resources,
        string outputType, int maximum, CancellationToken ct, string correlationId) =>
        Convert("forms/chromium/convert/html", [("index.html", html, "text/html"), .. resources],
            new Dictionary<string, string> { ["paperWidth"] = "8.27", ["paperHeight"] = "11.7",
                ["marginTop"] = "0.1", ["marginBottom"] = "0.1", ["marginLeft"] = "0.1", ["marginRight"] = "0.1" },
            outputType, maximum, ct, correlationId);

    public Task<byte[]> MergeAsync(IReadOnlyList<byte[]> pdfs, string outputType, int maximum, CancellationToken ct, string correlationId) =>
        Convert("forms/pdfengines/merge", pdfs.Select((pdf, index) => ($"part-{index}.pdf", pdf, "application/pdf")).ToArray(),
            new Dictionary<string, string>(), outputType, maximum, ct, correlationId);

    public async Task<byte[]> ConvertPdfAsync(byte[] pdf, string outputType, int maximum, CancellationToken ct, string correlationId)
    {
        var flavour = outputType switch { "pdfa-1" => "PDF/A-1b", "pdfa" or "pdfa-2" => "PDF/A-2b",
            "pdfa-3" => "PDF/A-3b", _ => throw new OcrProcessingException("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "forms/pdfengines/convert");
        AddCorrelation(request, correlationId);
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(pdf);
        content.Headers.ContentType = new("application/pdf");
        form.Add(content, "files", "document.pdf");
        form.Add(new StringContent(flavour), "pdfa");
        request.Content = form;
        var bytes = await Send(gotenberg, request, maximum, ct);
        if (!bytes.AsSpan().StartsWith("%PDF-"u8)) throw Invalid();
        return bytes;
    }

    private async Task<byte[]> Convert(string route, IReadOnlyList<(string Name, byte[] Content, string Media)> files,
        Dictionary<string, string> fields, string outputType, int maximum, CancellationToken ct, string correlationId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, route);
        AddCorrelation(request, correlationId);
        using var form = new MultipartFormDataContent();
        foreach (var file in files)
        {
            var content = new ByteArrayContent(file.Content);
            content.Headers.ContentType = new(file.Media);
            form.Add(content, "files", file.Name);
        }
        if (!string.Equals(outputType, "pdf", StringComparison.OrdinalIgnoreCase))
            fields["pdfa"] = outputType == "pdfa-3" ? "PDF/A-3b" : "PDF/A-2b";
        foreach (var field in fields) form.Add(new StringContent(field.Value, Encoding.UTF8), field.Key);
        request.Content = form;
        var bytes = await Send(gotenberg, request, maximum, ct);
        if (!bytes.AsSpan().StartsWith("%PDF-"u8)) throw Invalid();
        return bytes;
    }

    private static async Task<byte[]> Send(HttpClient client, HttpRequestMessage request, int maximum, CancellationToken ct)
    {
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                throw new OcrProcessingException("processing_failed", "OCR_ENGINE_UNAVAILABLE",
                    response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500);
            if (maximum < 1 || response.Content.Headers.ContentLength > maximum) throw Invalid();
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var count = await source.ReadAsync(buffer, ct);
                if (count == 0) break;
                if (output.Length + count > maximum) throw Invalid();
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }
        catch (HttpRequestException error) { throw new OcrProcessingException("processing_failed", "OCR_ENGINE_UNAVAILABLE", true, error); }
    }

    private static void AddCorrelation(HttpRequestMessage request, string correlationId)
    {
        if (!Guid.TryParseExact(correlationId, "D", out var value) || value.ToString() != correlationId)
            throw new OcrProcessingException("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false);
        request.Headers.Add("X-Correlation-ID", correlationId);
        request.Headers.Add("Gotenberg-Trace", correlationId);
    }

    private static void ValidateDetectedMedia(JsonElement metadata, string expected)
    {
        if (!metadata.TryGetProperty("Content-Type", out var contentType)) throw Invalid();
        if (contentType.ValueKind == JsonValueKind.Array && contentType.GetArrayLength() > 0) contentType = contentType[0];
        if (contentType.ValueKind != JsonValueKind.String ||
            !MediaTypeHeaderValue.TryParse(contentType.GetString(), out var detected)) throw Invalid();
        if (!string.Equals(detected.MediaType, expected, StringComparison.OrdinalIgnoreCase) &&
            !(expected == "text/rtf" && string.Equals(detected.MediaType, "application/rtf", StringComparison.OrdinalIgnoreCase)))
            throw Invalid();
    }

    private static OcrProcessingException Invalid() => new("processing_failed", "OCR_INVALID_OUTPUT", false);
}
