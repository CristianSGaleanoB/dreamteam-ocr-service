using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Azure;
using Azure.Core;
using OcrService.Application.Providers;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

/// <summary>Observed result of one Azure HTTP call, including uncertainty about submission acceptance.</summary>
public enum AzureCallDisposition {
    /// <summary>A valid 202 response supplied a verified operation identifier.</summary>
    Accepted,
    /// <summary>The saved operation is notStarted or running.</summary>
    Pending,
    /// <summary>The saved operation returned a validated succeeded response.</summary>
    Succeeded,
    /// <summary>Bounded PDF bytes passed transport-level type and header checks.</summary>
    Downloaded,
    /// <summary>A definite submission rejection was observed.</summary>
    Rejected,
    /// <summary>The POST may have been accepted; automatic replay is unsafe.</summary>
    Ambiguous,
    /// <summary>The read or local transfer validation failed.</summary>
    Failed }
/// <summary>Sanitized remote failure categories; no external error payload is retained here.</summary>
public enum AzureFailureKind {
    /// <summary>Transport failed during a remote request.</summary>
    Network,
    /// <summary>A remote request exceeded its bounded wait.</summary>
    Timeout,
    /// <summary>The provider rejected authentication.</summary>
    Authentication,
    /// <summary>The provider rejected the requested operation.</summary>
    Authorization,
    /// <summary>The remote request was invalid.</summary>
    InvalidRequest,
    /// <summary>The provider does not support the submitted content.</summary>
    UnsupportedContent,
    /// <summary>The submitted content exceeds an enforced size bound.</summary>
    ContentTooLarge,
    /// <summary>The provider rate-limited the operation.</summary>
    Throttled,
    /// <summary>The remote service was unavailable.</summary>
    ProviderUnavailable,
    /// <summary>The saved remote operation could not be found.</summary>
    OperationMissing,
    /// <summary>The response or result failed validation.</summary>
    InvalidResponse,
    /// <summary>The provider reported an unclassified terminal failure.</summary>
    ProviderFailed }
/// <summary>Acceptance/status knowledge, optional result bytes and retry delay from one remote call.</summary>
/// <param name="Disposition">Classification of this bounded operation.</param>
/// <param name="OperationId">Validated accepted Azure operation identifier when returned by this call.</param>
/// <param name="Content">Bounded JSON or PDF response bytes when this call returns content.</param>
/// <param name="Failure">Sanitized failure category from the remote call.</param>
/// <param name="HttpStatus">Observed HTTP status when available.</param>
/// <param name="RetryAfter">Provider-supplied minimum scheduling delay.</param>
public sealed record AzureCallResult(AzureCallDisposition Disposition, Guid? OperationId = null, byte[]? Content = null,
    AzureFailureKind? Failure = null, int? HttpStatus = null, TimeSpan? RetryAfter = null);
/// <summary>Finite submission, JSON and PDF transfer limits.</summary>
/// <param name="MaximumInputBytes">Maximum remote input size, in bytes.</param>
/// <param name="MaximumJsonBytes">Maximum remote JSON response size, in bytes.</param>
/// <param name="MaximumPdfBytes">Maximum remote PDF response size, in bytes.</param>
public sealed record AzureCallLimits(int MaximumInputBytes, int MaximumJsonBytes, int MaximumPdfBytes);
/// <summary>Prepared bytes and mapped recognition options for a single reserved analyze request.</summary>
/// <param name="Content">Prepared document bytes submitted to Azure recognition.</param>
/// <param name="SearchablePdf">Whether remote recognition must produce a searchable PDF.</param>
/// <param name="Locale">Mapped single-language locale, or null for automatic detection.</param>
/// <param name="Pages">Validated Azure page-selection expression, or null to select all supported pages.</param>
public sealed record AzureAnalysisDocument(ReadOnlyMemory<byte> Content, bool SearchablePdf, string? Locale = null, string? Pages = null);

public sealed partial class AzureDocumentClient
{
    /// <summary>Issues one analyze POST only from a committed submission reservation with matching checkpoint bytes.</summary>
    /// <param name="execution">Retained provider checkpoint with immutable binding, deadline and consumed counters.</param>
    /// <param name="document">Prepared recognition bytes with explicit model input metadata.</param>
    /// <param name="limits">Finite input, response and retry-delay bounds for one Azure call.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding observed acceptance/status knowledge, bounded result bytes and optional retry timing from one HTTP call.</returns>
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
    /// <summary>Reads status for the durably saved operation identifier without submitting new work.</summary>
    /// <param name="execution">Retained provider checkpoint with immutable binding, deadline and consumed counters.</param>
    /// <param name="limits">Finite input, response and retry-delay bounds for one Azure call.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding observed acceptance/status knowledge, bounded result bytes and optional retry timing from one HTTP call.</returns>
    public Task<AzureCallResult> PollAsync(ProviderExecutionSnapshot execution, AzureCallLimits limits,
        CancellationToken cancellationToken = default)
    {
        Validate(execution, limits, cancellationToken);
        if (execution.Progress.Phase is not (ProviderExecutionPhase.Submitted or ProviderExecutionPhase.Retrieving) || execution.Progress.OperationId is null)
            throw new ArgumentException("A saved Azure operation is required.", nameof(execution));
        return Send(execution, limits, RequestMethod.Get, ResultPath(execution) + "?api-version=" + configuration.ApiVersion,
            ReadOnlyMemory<byte>.Empty, submission: false, pdf: false, cancellationToken);
    }
    /// <summary>Downloads a bounded searchable PDF for the saved operation after recognition succeeds.</summary>
    /// <param name="execution">Retained provider checkpoint with immutable binding, deadline and consumed counters.</param>
    /// <param name="limits">Finite input, response and retry-delay bounds for one Azure call.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding observed acceptance/status knowledge, bounded result bytes and optional retry timing from one HTTP call.</returns>
    public Task<AzureCallResult> DownloadPdfAsync(ProviderExecutionSnapshot execution, AzureCallLimits limits,
        CancellationToken cancellationToken = default)
    {
        Validate(execution, limits, cancellationToken);
        if (execution.Progress.Phase != ProviderExecutionPhase.Retrieving || execution.Progress.OperationId is null)
            throw new ArgumentException("A completed saved Azure operation is required.", nameof(execution));
        return Send(execution, limits, RequestMethod.Get, ResultPath(execution) + "/pdf?api-version=" + configuration.ApiVersion,
            ReadOnlyMemory<byte>.Empty, submission: false, pdf: true, cancellationToken);
    }

    /// <summary>Configured model path beneath the validated Azure endpoint.</summary>
    private string ModelPath => "/documentintelligence/documentModels/" + configuration.ModelId;
    /// <summary>Builds the result path from the retained operation GUID rather than following an arbitrary remote URL.</summary>
    /// <param name="execution">Retained provider checkpoint with immutable binding, deadline and consumed counters.</param>
    /// <returns>The configured model result path for the saved operation GUID.</returns>
    private string ResultPath(ProviderExecutionSnapshot execution) => ModelPath + "/analyzeResults/" + execution.Progress.OperationId!.Value.ToString("D");

    /// <summary>Checks finite I/O limits, retained policy/resource binding, review state and consumed budgets before an HTTP call.</summary>
    /// <param name="execution">Retained provider checkpoint with immutable binding, deadline and consumed counters.</param>
    /// <param name="limits">Finite input, response and retry-delay bounds for one Azure call.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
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
    /// <param name="execution">Retained provider checkpoint with immutable binding, deadline and consumed counters.</param>
    /// <param name="limits">Finite input, response and retry-delay bounds for one Azure call.</param>
    /// <param name="method">Single HTTP method executed through the authenticated SDK pipeline.</param>
    /// <param name="path">Same-origin relative Azure operation path assembled by this adapter.</param>
    /// <param name="content">Exact content bytes consumed by this operation.</param>
    /// <param name="submission">Whether this call reserves or performs a remote analyze POST rather than a read.</param>
    /// <param name="pdf">Whether this request retrieves PDF bytes rather than JSON status.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding observed acceptance/status knowledge, bounded result bytes and optional retry timing from one HTTP call.</returns>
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

    /// <summary>Accepts only a same-host HTTPS operation location with the configured API version and a nonempty GUID.</summary>
    /// <param name="value">Returned operation-location URL to validate against the configured origin and model path.</param>
    /// <param name="operation">Bounded helper operation selected by the caller.</param>
    /// <returns>True only when the returned location identifies a valid same-origin configured operation.</returns>
    private bool TryOperation(string value, out Guid operation)
    {
        operation = default;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 ||
            uri.Host != new Uri(configuration.Endpoint).Host || uri.UserInfo.Length != 0 || value.Contains('@') || uri.Fragment.Length != 0 ||
            uri.Query != "?api-version=" + configuration.ApiVersion) return false;
        var prefix = ModelPath + "/analyzeResults/";
        return uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(uri.AbsolutePath[prefix.Length..], "D", out operation) && operation != Guid.Empty;
    }
    /// <summary>Validates positive page numbers and ascending ranges before encoding the remote query.</summary>
    /// <param name="pages">Optional Azure page-selection expression to validate.</param>
    /// <returns>True only for positive page numbers and ascending ranges.</returns>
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
    /// <summary>Maps HTTP status to safe failure and acceptance knowledge; uncertain POST failures remain ambiguous.</summary>
    /// <param name="status">Observed remote HTTP status.</param>
    /// <param name="submission">Whether this call reserves or performs a remote analyze POST rather than a read.</param>
    /// <param name="retryAfter">Provider-supplied minimum delay, when valid.</param>
    /// <returns>Observed acceptance/status knowledge, bounded result bytes and optional retry timing from one HTTP call.</returns>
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
    /// <summary>Returns the largest valid retry delay from supported Azure retry headers.</summary>
    /// <param name="headers">Provider response headers from which retry timing is read.</param>
    /// <returns>The largest supported valid provider retry delay, or null when absent.</returns>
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
    /// <summary>Streams response bytes into a finite buffer, rejecting an oversized body.</summary>
    /// <param name="source">Private source stream or path owned by the current operation.</param>
    /// <param name="maximum">Maximum accepted output or response size, in bytes.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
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
