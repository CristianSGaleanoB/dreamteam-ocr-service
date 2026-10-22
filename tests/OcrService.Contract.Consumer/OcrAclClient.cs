using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OcrService.Contract.Consumer;

// Reference consumer for the OCR ACL adapter. The real ACL is not implemented
// yet: this class is the executable statement of what it must do against
// ocr-service. Move or replace it when the ACL exists; the pact is what counts.
public sealed class OcrAclClient(HttpClient http)
{
    private const string InvalidInput = "urn:ocr:invalid-input";
    private const string UnsupportedMediaType = "urn:ocr:unsupported-media-type";
    private const string EngineFailure = "urn:ocr:engine-failure";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // Absent options must be omitted, not sent as null.
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<OcrAclResult> ExtractAsync(
        byte[] document,
        string mimeType,
        string correlationId,
        OcrAclOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/ocr")
        {
            Content = JsonContent.Create(
                new OcrRequest(mimeType, Convert.ToBase64String(document), options), options: Json),
        };
        request.Headers.Add("X-Correlation-Id", correlationId);

        using var response = await http.SendAsync(request, cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadFromJsonAsync<OcrResponse>(Json, cancellationToken)
                ?? throw new InvalidDataException("The OCR service returned an empty body.");
            return new OcrAclResult(
                body.Text, body.Archive is null ? null : Convert.FromBase64String(body.Archive.Content));
        }

        var problem = await ReadProblemAsync(response, cancellationToken);
        throw (response.StatusCode, problem?.Type) switch
        {
            (HttpStatusCode.UnprocessableEntity, InvalidInput) =>
                new OcrAclInvalidInputException(problem.Title),
            (HttpStatusCode.UnsupportedMediaType, UnsupportedMediaType) =>
                new OcrAclUnsupportedMediaTypeException(problem.Title),
            (HttpStatusCode.InternalServerError, EngineFailure) =>
                new OcrAclEngineFailureException(problem.Title),
            _ => new HttpRequestException(
                $"Unexpected OCR service response: {(int)response.StatusCode}.", null, response.StatusCode),
        };
    }

    private static async Task<Problem?> ReadProblemAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<Problem>(Json, cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record OcrRequest(string MimeType, string Content, OcrAclOptions? Options);

    private sealed record OcrResponse(string Text, Archive? Archive);

    private sealed record Archive(string MimeType, string Content);

    private sealed record Problem([property: JsonPropertyName("type")] string Type, string Title);
}

// Null members are not sent: the service applies its defaults.
// Mode: auto | redo | force | off. Clean: none | clean | clean-final.
public sealed record OcrAclOptions(
    string? Mode = null,
    int? Pages = null,
    bool? ProduceArchive = null,
    int? ImageDpi = null,
    bool? Rotate = null,
    bool? Deskew = null,
    string? Clean = null,
    double? MaxImagePixels = null);

// Archive is null when the service produced none (not requested, signed or encrypted PDF).
public sealed record OcrAclResult(string Text, byte[]? Archive);

// The document is unusable: retrying the same bytes cannot succeed.
public sealed class OcrAclInvalidInputException(string message) : Exception(message);

// The media type is not supported: retrying the same request cannot succeed.
public sealed class OcrAclUnsupportedMediaTypeException(string message) : Exception(message);

// The engine failed on a valid document: the failure is not the caller's fault.
public sealed class OcrAclEngineFailureException(string message) : Exception(message);
