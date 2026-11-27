using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OcrService.Application.Engines;

namespace OcrService.Infrastructure.Engines;

/// <summary>Bounded HTTP adapters for dedicated Tika extraction and Gotenberg document conversion.</summary>
/// <param name="tika">Dedicated bounded Tika HTTP client with OCR disabled per request.</param>
/// <param name="gotenberg">Dedicated bounded conversion HTTP client.</param>
public sealed class DocumentDependencies(HttpClient tika, HttpClient gotenberg)
{
    /// <summary>Requests text/metadata with Tika OCR disabled and verifies the detected source media type.</summary>
    /// <param name="input">Original document bytes supplied for processing.</param>
    /// <param name="media">Declared original media identity.</param>
    /// <param name="fileName">Logical source filename used for conversion/media validation.</param>
    /// <param name="maximum">Maximum accepted output or response size, in bytes.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <param name="correlationId">Canonical correlation GUID propagated to dependency request headers.</param>
    /// <returns>A task yielding a cloned first Tika metadata/text object after detected-media validation.</returns>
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

    /// <summary>Converts Office bytes through the dedicated LibreOffice route with index updates disabled.</summary>
    /// <param name="input">Original document bytes supplied for processing.</param>
    /// <param name="media">Declared original media identity.</param>
    /// <param name="outputType">Requested PDF or PDF/A output flavor.</param>
    /// <param name="maximum">Maximum accepted output or response size, in bytes.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <param name="correlationId">Canonical correlation GUID propagated to dependency request headers.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
    public Task<byte[]> ConvertOfficeAsync(byte[] input, string media, string outputType, int maximum, CancellationToken ct, string correlationId) =>
        Convert("forms/libreoffice/convert", [("document" + DocumentFormats.Extensions[media], input, media)],
            new Dictionary<string, string> { ["updateIndexes"] = "false" }, outputType, maximum, ct, correlationId);

    /// <summary>Converts supplied HTML and inline resources using the saved PDF intent.</summary>
    /// <param name="html">Supplied message HTML bytes.</param>
    /// <param name="resources">Caller-supplied inline resources accompanying message HTML.</param>
    /// <param name="outputType">Requested PDF or PDF/A output flavor.</param>
    /// <param name="maximum">Maximum accepted output or response size, in bytes.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <param name="correlationId">Canonical correlation GUID propagated to dependency request headers.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
    public Task<byte[]> ConvertHtmlAsync(byte[] html, IReadOnlyList<(string Name, byte[] Content, string Media)> resources,
        string outputType, int maximum, CancellationToken ct, string correlationId) =>
        Convert("forms/chromium/convert/html", [("index.html", html, "text/html"), .. resources],
            new Dictionary<string, string> { ["paperWidth"] = "8.27", ["paperHeight"] = "11.7",
                ["marginTop"] = "0.1", ["marginBottom"] = "0.1", ["marginLeft"] = "0.1", ["marginRight"] = "0.1" },
            outputType, maximum, ct, correlationId);

    /// <summary>Combines ordered PDF parts through the dedicated conversion dependency.</summary>
    /// <param name="pdfs">PDF parts in the required merge order.</param>
    /// <param name="outputType">Requested PDF or PDF/A output flavor.</param>
    /// <param name="maximum">Maximum accepted output or response size, in bytes.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <param name="correlationId">Canonical correlation GUID propagated to dependency request headers.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
    public Task<byte[]> MergeAsync(IReadOnlyList<byte[]> pdfs, string outputType, int maximum, CancellationToken ct, string correlationId) =>
        Convert("forms/pdfengines/merge", pdfs.Select((pdf, index) => ($"part-{index}.pdf", pdf, "application/pdf")).ToArray(),
            new Dictionary<string, string>(), outputType, maximum, ct, correlationId);

    /// <summary>Converts PDF bytes to the explicitly requested PDF/A flavor.</summary>
    /// <param name="pdf">PDF bytes supplied to the dedicated conversion dependency.</param>
    /// <param name="outputType">Requested PDF or PDF/A output flavor.</param>
    /// <param name="maximum">Maximum accepted output or response size, in bytes.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <param name="correlationId">Canonical correlation GUID propagated to dependency request headers.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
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

    /// <summary>Builds one bounded multipart conversion request and checks the PDF response header.</summary>
    /// <param name="route">Fixed relative conversion-service route.</param>
    /// <param name="files">Ordered conversion inputs and their names/media types.</param>
    /// <param name="fields">Bounded multipart conversion options.</param>
    /// <param name="outputType">Requested PDF or PDF/A output flavor.</param>
    /// <param name="maximum">Maximum accepted output or response size, in bytes.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <param name="correlationId">Canonical correlation GUID propagated to dependency request headers.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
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

    /// <summary>Streams a finite dependency response and classifies unavailable versus terminal dependency failures.</summary>
    /// <param name="client">Existing bounded HTTP client used for the dependency request.</param>
    /// <param name="request">HTTP request to the dedicated extraction or conversion dependency.</param>
    /// <param name="maximum">Maximum accepted output or response size, in bytes.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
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

    /// <summary>Requires a canonical correlation GUID and propagates it to both dependency trace headers.</summary>
    /// <param name="request">HTTP request to the dedicated extraction or conversion dependency.</param>
    /// <param name="correlationId">Canonical correlation GUID propagated to dependency request headers.</param>
    private static void AddCorrelation(HttpRequestMessage request, string correlationId)
    {
        if (!Guid.TryParseExact(correlationId, "D", out var value) || value.ToString() != correlationId)
            throw new OcrProcessingException("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false);
        request.Headers.Add("X-Correlation-ID", correlationId);
        request.Headers.Add("Gotenberg-Trace", correlationId);
    }

    /// <summary>Requires Tika media detection to match the declared input, retaining the explicit RTF alias.</summary>
    /// <param name="metadata">Detected document metadata returned by Tika.</param>
    /// <param name="expected">Declared media identity that detection must match.</param>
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

    /// <summary>Creates the stable invalid dependency-output failure.</summary>
    /// <returns>A stable safe processing failure without untrusted response content.</returns>
    private static OcrProcessingException Invalid() => new("processing_failed", "OCR_INVALID_OUTPUT", false);
}
