using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Azure;
using Azure.Core;
using OcrService.Application.Providers;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

public enum AzureCallDisposition { Accepted, Pending, Succeeded, Downloaded, Rejected, Ambiguous, Failed }
public enum AzureFailureKind { Network, Timeout, Authentication, Authorization, InvalidRequest, UnsupportedContent, ContentTooLarge, Throttled, ProviderUnavailable, OperationMissing, InvalidResponse, ProviderFailed }
public sealed record AzureCallResult(AzureCallDisposition Disposition, Guid? OperationId = null, byte[]? Content = null,
    AzureFailureKind? Failure = null, int? HttpStatus = null, TimeSpan? RetryAfter = null);
public sealed record AzureCallLimits(int MaximumInputBytes, int MaximumJsonBytes, int MaximumPdfBytes);
public sealed record AzureAnalysisDocument(ReadOnlyMemory<byte> Content, bool SearchablePdf, string? Locale = null, string? Pages = null);

public sealed partial class AzureDocumentClient
{
    public Task<AzureCallResult> SubmitAsync(ProviderExecutionSnapshot execution, AzureAnalysisDocument document,
        AzureCallLimits limits, CancellationToken cancellationToken = default)
    {
        Validate(execution, limits, cancellationToken);
        if (execution.Progress.Phase != ProviderExecutionPhase.SubmissionReserved || execution.Progress.SubmissionId is null ||
            execution.Progress.OperationId is not null || execution.Progress.SubmissionAttempts < 1)
            throw new ArgumentException("A positively committed submission reservation is required.", nameof(execution));
        if (document.Content.Length == 0 || document.Content.Length > limits.MaximumInputBytes)
            return Task.FromResult(new AzureCallResult(AzureCallDisposition.Failed, Failure: AzureFailureKind.ContentTooLarge));
        var prepared = execution.Payloads.SingleOrDefault(p => p.Kind == ProviderPayloadKind.PreparedInput);
        if (prepared is not null && (prepared.ByteLength != document.Content.Length ||
            prepared.Sha256 != Convert.ToHexStringLower(SHA256.HashData(document.Content.Span))))
            throw new InvalidDataException("Submitted representation does not match its checkpoint.");
        if (document.Locale is not null && (document.Locale.Length < 2 ||
            !document.Locale.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) ||
            document.Pages is not null && !ValidPages(document.Pages))
            throw new ArgumentException("Invalid mapped Azure document options.", nameof(document));
        var query = "?api-version=" + configuration.ApiVersion + (document.SearchablePdf ? "&output=pdf" : "") +
            (document.Locale is null ? "" : "&locale=" + Uri.EscapeDataString(document.Locale)) +
            (document.Pages is null ? "" : "&pages=" + Uri.EscapeDataString(document.Pages));
        return Send(execution, limits, RequestMethod.Post, ModelPath + ":analyze" + query, document.Content,
            submission: true, pdf: false, cancellationToken);
    }
    public Task<AzureCallResult> PollAsync(ProviderExecutionSnapshot execution, AzureCallLimits limits,
        CancellationToken cancellationToken = default)
    {
        Validate(execution, limits, cancellationToken);
        if (execution.Progress.Phase is not (ProviderExecutionPhase.Submitted or ProviderExecutionPhase.Retrieving) || execution.Progress.OperationId is null)
            throw new ArgumentException("A saved Azure operation is required.", nameof(execution));
        return Send(execution, limits, RequestMethod.Get, ResultPath(execution) + "?api-version=" + configuration.ApiVersion,
            ReadOnlyMemory<byte>.Empty, submission: false, pdf: false, cancellationToken);
    }
    public Task<AzureCallResult> DownloadPdfAsync(ProviderExecutionSnapshot execution, AzureCallLimits limits,
        CancellationToken cancellationToken = default)
    {
        Validate(execution, limits, cancellationToken);
        if (execution.Progress.Phase != ProviderExecutionPhase.Retrieving || execution.Progress.OperationId is null)
            throw new ArgumentException("A completed saved Azure operation is required.", nameof(execution));
        return Send(execution, limits, RequestMethod.Get, ResultPath(execution) + "/pdf?api-version=" + configuration.ApiVersion,
            ReadOnlyMemory<byte>.Empty, submission: false, pdf: true, cancellationToken);
    }

    private string ModelPath => "/documentintelligence/documentModels/" + configuration.ModelId;
    private string ResultPath(ProviderExecutionSnapshot execution) => ModelPath + "/analyzeResults/" + execution.Progress.OperationId!.Value.ToString("D");

    private void Validate(ProviderExecutionSnapshot execution, AzureCallLimits limits, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (limits.MaximumInputBytes <= 0 || limits.MaximumJsonBytes <= 0 || limits.MaximumPdfBytes <= 0)
            throw new ArgumentException("Finite provider I/O limits are required.", nameof(limits));
        if (execution.Binding.Policy.ProviderId != OcrProviderPolicy.AzureDocumentIntelligence ||
            execution.Binding.ResourceAlias != configuration.ResourceAlias || execution.Binding.ModelId != configuration.ModelId ||
            execution.Binding.ApiVersion != configuration.ApiVersion || execution.RequiresReview || execution.CleanupEligible ||
            execution.Progress.SubmissionAttempts > execution.Limits.MaximumSubmissionAttempts ||
            execution.Progress.StatusCalls > execution.Limits.MaximumStatusCalls || execution.Progress.ReadFailures > execution.Limits.MaximumReadFailures)
            throw new ArgumentException("Azure execution does not match its retained policy.", nameof(execution));
    }

    /// <summary>One authenticated SDK-pipeline request, with no internal polling loop or retry owner.</summary>
    private async Task<AzureCallResult> Send(ProviderExecutionSnapshot execution, AzureCallLimits limits, RequestMethod method,
        string path, ReadOnlyMemory<byte> content, bool submission, bool pdf, CancellationToken ct)
    {
        var remaining = execution.Deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return new(AzureCallDisposition.Failed, Failure: AzureFailureKind.Timeout);
        if (execution.Progress.NextDueAt > DateTimeOffset.UtcNow)
            throw new ArgumentException("The durable provider operation is not due.", nameof(execution));
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(remaining < TimeSpan.FromSeconds(submission ? configuration.SubmissionTimeoutSeconds : configuration.RequestTimeoutSeconds)
            ? remaining : TimeSpan.FromSeconds(submission ? configuration.SubmissionTimeoutSeconds : configuration.RequestTimeoutSeconds));
        using var message = Client.Pipeline.CreateMessage();
        message.BufferResponse = false;
        message.Request.Method = method;
        message.Request.Uri.Reset(new Uri(new Uri(configuration.Endpoint), path));
        message.Request.Headers.SetValue("Accept", pdf ? "application/pdf" : "application/json");
        if (submission)
        {
            message.Request.Headers.SetValue("Content-Type", "application/octet-stream");
            message.Request.Headers.SetValue("x-ms-client-request-id", execution.Progress.SubmissionId!.Value.ToString("D"));
            message.Request.Content = RequestContent.Create(content);
        }
        try
        {
            await Client.Pipeline.SendAsync(message, attempt.Token);
            var response = message.Response;
            var retryAfter = RetryAfter(response.Headers);
            if (submission)
            {
                if (response.Status == 202 && response.Headers.TryGetValue("Operation-Location", out var location) && TryOperation(location, out var operation))
                    return new(AzureCallDisposition.Accepted, operation, HttpStatus: response.Status, RetryAfter: retryAfter);
                return Error(response.Status, submission: true, retryAfter);
            }
            if (response.Status != 200) return Error(response.Status, submission: false, retryAfter);
            var maximum = pdf ? limits.MaximumPdfBytes : limits.MaximumJsonBytes;
            long? declaredLength = null;
            if (response.Headers.TryGetValue("Content-Length", out var contentLength))
            {
                if (!long.TryParse(contentLength, NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length < 0 || length > maximum)
                    return new(AzureCallDisposition.Failed, Failure: AzureFailureKind.InvalidResponse, HttpStatus: 200);
                declaredLength = length;
            }
            var bytes = await ReadBounded(response.ContentStream, maximum, attempt.Token);
            if (declaredLength is not null && declaredLength != bytes.Length)
                return new(AzureCallDisposition.Failed, Failure: AzureFailureKind.InvalidResponse, HttpStatus: 200);
            if (pdf)
            {
                if (!response.Headers.TryGetValue("Content-Type", out var mediaType) ||
                    !mediaType.Split(';')[0].Trim().Equals("application/pdf", StringComparison.OrdinalIgnoreCase) || !bytes.AsSpan().StartsWith("%PDF-"u8))
                    return new(AzureCallDisposition.Failed, Failure: AzureFailureKind.InvalidResponse, HttpStatus: 200);
                // Header/type validation is not PDF/A or complete artifact qualification.
                return new(AzureCallDisposition.Downloaded, execution.Progress.OperationId, bytes, HttpStatus: 200);
            }
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != root.EnumerateObject().Count() ||
                !root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
                return new(AzureCallDisposition.Failed, Failure: AzureFailureKind.InvalidResponse, HttpStatus: 200);
            if (status.GetString() is "running" or "notStarted")
                return new(AzureCallDisposition.Pending, execution.Progress.OperationId, HttpStatus: 200, RetryAfter: retryAfter);
            if (status.GetString() == "failed") return new(AzureCallDisposition.Failed, Failure: AzureFailureKind.ProviderFailed, HttpStatus: 200);
            if (status.GetString() == "succeeded" && root.TryGetProperty("analyzeResult", out var result) &&
                result.ValueKind == JsonValueKind.Object && result.TryGetProperty("modelId", out var model) && model.GetString() == configuration.ModelId &&
                result.TryGetProperty("apiVersion", out var api) && api.GetString() == configuration.ApiVersion)
                return new(AzureCallDisposition.Succeeded, execution.Progress.OperationId, bytes, HttpStatus: 200);
            return new(AzureCallDisposition.Failed, Failure: AzureFailureKind.InvalidResponse, HttpStatus: 200);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new(submission ? AzureCallDisposition.Ambiguous : AzureCallDisposition.Failed, Failure: AzureFailureKind.Timeout); }
        catch (Exception error) when (error is HttpRequestException or IOException || error is RequestFailedException { Status: 0 })
        { return new(submission ? AzureCallDisposition.Ambiguous : AzureCallDisposition.Failed, Failure: AzureFailureKind.Network); }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException)
        { return new(submission ? AzureCallDisposition.Ambiguous : AzureCallDisposition.Failed, Failure: AzureFailureKind.InvalidResponse); }
    }

    private bool TryOperation(string value, out Guid operation)
    {
        operation = default;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 ||
            uri.Host != new Uri(configuration.Endpoint).Host || uri.UserInfo.Length != 0 || value.Contains('@') || uri.Fragment.Length != 0 ||
            uri.Query != "?api-version=" + configuration.ApiVersion) return false;
        var prefix = ModelPath + "/analyzeResults/";
        return uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(uri.AbsolutePath[prefix.Length..], "D", out operation) && operation != Guid.Empty;
    }
    private static bool ValidPages(string pages)
    {
        foreach (var item in pages.Split(','))
        {
            var range = item.Trim().Split('-');
            if (range.Length is < 1 or > 2 || !int.TryParse(range[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first) || first <= 0)
                return false;
            if (range.Length == 2 && (!int.TryParse(range[1], NumberStyles.None, CultureInfo.InvariantCulture, out var last) || last < first))
                return false;
        }
        return true;
    }
    private static AzureCallResult Error(int status, bool submission, TimeSpan? retryAfter)
    {
        var failure = status switch
        {
            401 => AzureFailureKind.Authentication, 403 => AzureFailureKind.Authorization, 400 => AzureFailureKind.InvalidRequest,
            413 => AzureFailureKind.ContentTooLarge, 415 => AzureFailureKind.UnsupportedContent, 429 => AzureFailureKind.Throttled,
            404 => AzureFailureKind.OperationMissing, >= 500 and <= 599 => AzureFailureKind.ProviderUnavailable,
            408 => AzureFailureKind.Timeout, _ => AzureFailureKind.InvalidResponse
        };
        return new(submission ? status is 400 or 401 or 403 or 404 or 413 or 415 or 429 ? AzureCallDisposition.Rejected : AzureCallDisposition.Ambiguous
            : AzureCallDisposition.Failed, Failure: failure, HttpStatus: status, RetryAfter: retryAfter);
    }
    private static TimeSpan? RetryAfter(ResponseHeaders headers)
    {
        TimeSpan? delay = null;
        foreach (var name in new[] { "Retry-After", "retry-after-ms", "x-ms-retry-after-ms" })
        {
            if (!headers.TryGetValue(name, out var value)) continue;
            TimeSpan? candidate = null;
            if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 0)
            {
                var ticks = name == "Retry-After" ? TimeSpan.TicksPerSecond : TimeSpan.TicksPerMillisecond;
                if (number <= long.MaxValue / ticks) candidate = TimeSpan.FromTicks(number * ticks);
            }
            else if (name == "Retry-After" && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                candidate = date <= DateTimeOffset.UtcNow ? TimeSpan.Zero : date - DateTimeOffset.UtcNow;
            if (candidate is not null && (delay is null || candidate > delay)) delay = candidate;
        }
        return delay;
    }
    private static async Task<byte[]> ReadBounded(Stream? source, int maximum, CancellationToken ct)
    {
        if (source is null) return [];
        using var output = new MemoryStream();
        var buffer = new byte[Math.Min(maximum, 81920)];
        while (true)
        {
            var count = await source.ReadAsync(buffer, ct);
            if (count == 0) return output.ToArray();
            if (output.Length + count > maximum) throw new InvalidDataException("Provider response exceeds the configured bound.");
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
        }
    }
}
