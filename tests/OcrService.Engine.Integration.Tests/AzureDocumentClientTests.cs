using System.Net;
using System.Text;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Providers;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

namespace OcrService.Engine.Integration.Tests;

public sealed class AzureDocumentClientTests
{
    private static readonly AzureCallLimits Limits = new(1000, 2000, 4000);
    private static readonly Guid OperationId = Guid.Parse("12345678-1234-4234-8234-123456789012");
    private static readonly string OperationUrl = $"https://synthetic-resource.example.test/documentintelligence/documentModels/prebuilt-read/analyzeResults/{OperationId:D}?api-version=2024-11-30";
    private static ProviderExecutionSnapshot State(ProviderExecutionPhase phase = ProviderExecutionPhase.SubmissionReserved) => new(
        new JobKey(Guid.NewGuid(), 1), new(new(OcrProviderPolicy.AzureDocumentIntelligence, 1, new('e', 64), new('d', 64)),
            "synthetic-resource", "prebuilt-read", "2024-11-30"), new(2, 10, 3), DateTimeOffset.UtcNow.AddSeconds(30),
        new(phase, DateTimeOffset.UtcNow.AddSeconds(-1), Guid.NewGuid(), phase == ProviderExecutionPhase.SubmissionReserved ? null : OperationId,
            1, phase == ProviderExecutionPhase.SubmissionReserved ? 0 : 1), 1, 8000, 0, 4000, "cloud-in", "cloud-out", false, false, []);

    [Fact]
    public async Task SubmissionSendsExactlyOneAuthenticatedBoundedPostAndReturnsOnlyOperationIdentity()
    {
        using var fixture = new Fixture(_ => Accepted());
        var result = await fixture.Client.SubmitAsync(State(), new("synthetic"u8.ToArray(), true, "en", "1-2"), Limits);
        Assert.Equal(AzureCallDisposition.Accepted, result.Disposition); Assert.Equal(OperationId, result.OperationId);
        Assert.Null(result.Content); Assert.Single(fixture.Handler.Requests);
        var request = fixture.Handler.Requests.Single(); Assert.Equal("POST", request.Method); Assert.True(request.Credential);
        Assert.Equal("synthetic", request.Body); Assert.Contains("output=pdf", request.Uri.Query);
        Assert.Contains("api-version=2024-11-30", request.Uri.Query); Assert.Contains("locale=en", request.Uri.Query);
        Assert.Equal("application/octet-stream", request.ContentType); Assert.Contains("pages=1-2", request.Uri.Query);
    }

    [Theory]
    [InlineData("https://unapproved.example.test/documentintelligence/documentModels/prebuilt-read/analyzeResults/12345678-1234-4234-8234-123456789012?api-version=2024-11-30")]
    [InlineData("https://synthetic-resource.example.test/wrong/12345678-1234-4234-8234-123456789012?api-version=2024-11-30")]
    [InlineData("https://synthetic-resource.example.test/documentintelligence/documentModels/prebuilt-read/analyzeResults/12345678-1234-4234-8234-123456789012?api-version=other")]
    [InlineData("https://synthetic-resource.example.test/documentintelligence/documentModels/prebuilt-read/analyzeResults/not-an-id?api-version=2024-11-30")]
    [InlineData("")]
    public async Task UntrustedOrMissingOperationLocationIsAnAmbiguousSubmissionWithoutFollowUp(string location)
    {
        using var fixture = new Fixture(_ => Accepted(location));
        var result = await fixture.Client.SubmitAsync(State(), new("synthetic"u8.ToArray(), false), Limits);
        Assert.Equal(AzureCallDisposition.Ambiguous, result.Disposition); Assert.Null(result.OperationId);
        Assert.Single(fixture.Handler.Requests);
    }

    [Theory]
    [InlineData(401, AzureFailureKind.Authentication)]
    [InlineData(403, AzureFailureKind.Authorization)]
    [InlineData(429, AzureFailureKind.Throttled)]
    [InlineData(400, AzureFailureKind.InvalidRequest)]
    [InlineData(413, AzureFailureKind.ContentTooLarge)]
    [InlineData(415, AzureFailureKind.UnsupportedContent)]
    public async Task ConclusiveSubmissionRejectionsAreSafeAndNeverMultiplied(int status, AzureFailureKind failure)
    {
        using var fixture = new Fixture(_ => Response(status, "{\"error\":{\"message\":\"sensitive synthetic provider detail\"}}"));
        var result = await fixture.Client.SubmitAsync(State(), new("synthetic"u8.ToArray(), false), Limits);
        Assert.Equal(AzureCallDisposition.Rejected, result.Disposition); Assert.Equal(failure, result.Failure);
        Assert.DoesNotContain("sensitive", result.ToString()); Assert.Null(result.Content); Assert.Single(fixture.Handler.Requests);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(408)]
    [InlineData(302)]
    public async Task UncertainSubmissionResponsesDoNotPermitAutomaticResubmission(int status)
    {
        using var fixture = new Fixture(_ => Response(status));
        var result = await fixture.Client.SubmitAsync(State(), new("synthetic"u8.ToArray(), false), Limits);
        Assert.Equal(AzureCallDisposition.Ambiguous, result.Disposition); Assert.Single(fixture.Handler.Requests);
    }

    [Fact]
    public async Task SavedOperationCanBePolledByAnotherClientWithoutPostingAgain()
    {
        using var first = new Fixture(_ => Accepted());
        var accepted = await first.Client.SubmitAsync(State(), new("synthetic"u8.ToArray(), false), Limits);
        using var recovered = new Fixture(_ => Response(200, "{\"status\":\"running\"}"));
        var state = State(ProviderExecutionPhase.Submitted) with { Progress = State(ProviderExecutionPhase.Submitted).Progress with { OperationId = accepted.OperationId } };
        var pending = await recovered.Client.PollAsync(state, Limits);
        Assert.Equal(AzureCallDisposition.Pending, pending.Disposition);
        Assert.Equal(OperationUrl, recovered.Handler.Requests.Single().Uri.AbsoluteUri); Assert.Equal("GET", recovered.Handler.Requests.Single().Method);
        Assert.Single(first.Handler.Requests);
    }

    [Fact]
    public async Task SuccessfulStatusRetrievesBoundedJsonAndIndependentPdfForTheSameId()
    {
        using var fixture = new Fixture(request => request.RequestUri!.AbsolutePath.EndsWith("/pdf", StringComparison.Ordinal)
            ? Response(200, "%PDF-synthetic", "application/pdf")
            : Response(200, "{\"status\":\"succeeded\",\"analyzeResult\":{\"modelId\":\"prebuilt-read\",\"apiVersion\":\"2024-11-30\",\"content\":\"synthetic text\",\"pages\":[{\"pageNumber\":1}]}}"));
        var result = await fixture.Client.PollAsync(State(ProviderExecutionPhase.Submitted), Limits);
        Assert.Equal(AzureCallDisposition.Succeeded, result.Disposition); Assert.Contains("synthetic text", Encoding.UTF8.GetString(result.Content!));
        var pdf = await fixture.Client.DownloadPdfAsync(State(ProviderExecutionPhase.Retrieving), Limits);
        Assert.Equal(AzureCallDisposition.Downloaded, pdf.Disposition); Assert.Equal("%PDF-synthetic", Encoding.UTF8.GetString(pdf.Content!));
        Assert.All(fixture.Handler.Requests, r => Assert.Equal("GET", r.Method)); Assert.Equal(2, fixture.Handler.Requests.Count);
    }

    [Fact]
    public async Task RetryAfterGuidanceIsReturnedWithoutSleepingOrRetrying()
    {
        using var fixture = new Fixture(_ => { var response = Response(429); response.Headers.TryAddWithoutValidation("Retry-After", "12"); return response; });
        var result = await fixture.Client.PollAsync(State(ProviderExecutionPhase.Submitted), Limits);
        Assert.Equal(TimeSpan.FromSeconds(12), result.RetryAfter); Assert.Single(fixture.Handler.Requests);
    }

    [Theory]
    [InlineData("{\"status\":\"unknown\"}")]
    [InlineData("{\"status\":\"succeeded\"}")]
    [InlineData("not JSON")]
    [InlineData("{\"status\":\"succeeded\",\"analyzeResult\":{\"modelId\":\"wrong\",\"apiVersion\":\"2024-11-30\"}}")]
    public async Task UnexpectedProviderResponsesAreExplicitFailures(string json)
    {
        using var fixture = new Fixture(_ => Response(200, json));
        var result = await fixture.Client.PollAsync(State(ProviderExecutionPhase.Submitted), Limits);
        Assert.Equal(AzureCallDisposition.Failed, result.Disposition); Assert.Equal(AzureFailureKind.InvalidResponse, result.Failure);
    }

    [Fact]
    public async Task InvalidBindingDeadlineOrCancellationSendsNothing()
    {
        using var fixture = new Fixture(_ => Accepted()); var state = State();
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Client.SubmitAsync(state with { Binding = state.Binding with { ResourceAlias = "different" } }, new("synthetic"u8.ToArray(), false), Limits));
        Assert.Equal(AzureFailureKind.Timeout, (await fixture.Client.SubmitAsync(state with { Deadline = DateTimeOffset.UtcNow.AddSeconds(-1) }, new("synthetic"u8.ToArray(), false), Limits)).Failure);
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Client.PollAsync(State(ProviderExecutionPhase.Submitted), Limits, canceled.Token));
        Assert.Empty(fixture.Handler.Requests);
    }

    [Fact]
    public async Task OversizedResponseIsRejectedInsteadOfTruncatedIntoSuccess()
    {
        using var fixture = new Fixture(_ => Response(200, new string('x', 2001)));
        var result = await fixture.Client.PollAsync(State(ProviderExecutionPhase.Submitted), Limits);
        Assert.Equal(AzureCallDisposition.Failed, result.Disposition); Assert.Equal(AzureFailureKind.InvalidResponse, result.Failure); Assert.Null(result.Content);
    }

    [Fact]
    public async Task NetworkLossAfterSendRemainsAmbiguousAndDoesNotRepeatPost()
    {
        using var fixture = new Fixture(_ => throw new HttpRequestException("synthetic network interruption"));
        var result = await fixture.Client.SubmitAsync(State(), new("synthetic"u8.ToArray(), false), Limits);
        Assert.Equal(AzureCallDisposition.Ambiguous, result.Disposition); Assert.Equal(AzureFailureKind.Network, result.Failure); Assert.Single(fixture.Handler.Requests);
    }

    [Theory]
    [InlineData(401, AzureFailureKind.Authentication)]
    [InlineData(403, AzureFailureKind.Authorization)]
    [InlineData(404, AzureFailureKind.OperationMissing)]
    [InlineData(503, AzureFailureKind.ProviderUnavailable)]
    public async Task ReadFailuresRetainKnownOperationAndNeverSubmitDocuments(int status, AzureFailureKind kind)
    {
        using var fixture = new Fixture(_ => Response(status));
        var result = await fixture.Client.PollAsync(State(ProviderExecutionPhase.Submitted), Limits);
        Assert.Equal(AzureCallDisposition.Failed, result.Disposition); Assert.Equal(kind, result.Failure);
        Assert.Equal("GET", fixture.Handler.Requests.Single().Method);
    }

    [Fact]
    public async Task LargestRetryGuidanceWinsWithoutResettingOperationBudget()
    {
        using var fixture = new Fixture(_ =>
        {
            var response = Response(429); response.Headers.TryAddWithoutValidation("Retry-After", "2");
            response.Headers.TryAddWithoutValidation("retry-after-ms", "4000"); response.Headers.TryAddWithoutValidation("x-ms-retry-after-ms", "3000"); return response;
        });
        Assert.Equal(TimeSpan.FromSeconds(4), (await fixture.Client.PollAsync(State(ProviderExecutionPhase.Submitted), Limits)).RetryAfter);
        Assert.Single(fixture.Handler.Requests);
    }

    [Fact]
    public async Task PdfTypeAndLengthMismatchCannotBecomeDownloadedContent()
    {
        using var fixture = new Fixture(_ =>
        {
            var response = Response(200, "%PDF-incomplete", "application/pdf"); response.Content.Headers.ContentLength = 2000; return response;
        });
        var result = await fixture.Client.DownloadPdfAsync(State(ProviderExecutionPhase.Retrieving), Limits);
        Assert.Equal(AzureCallDisposition.Failed, result.Disposition); Assert.Equal(AzureFailureKind.InvalidResponse, result.Failure);
        Assert.Null(result.Content);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("2-1")]
    [InlineData("2--3")]
    [InlineData("1,")]
    public async Task InvalidMappedPageRangesAreRejectedBeforeSubmission(string pages)
    {
        using var fixture = new Fixture(_ => Accepted());
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Client.SubmitAsync(State(), new("synthetic"u8.ToArray(), false, Pages: pages), Limits));
        Assert.Empty(fixture.Handler.Requests);
    }

    [Fact]
    public async Task DueTimeInputLimitsAndPreparedDigestAreEnforcedBeforeSending()
    {
        using var fixture = new Fixture(_ => Accepted()); var state = State();
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Client.SubmitAsync(state with { Progress = state.Progress with { NextDueAt = DateTimeOffset.UtcNow.AddSeconds(20) } }, new("synthetic"u8.ToArray(), false), Limits));
        Assert.Equal(AzureFailureKind.ContentTooLarge, (await fixture.Client.SubmitAsync(state, new(new byte[1001], false), Limits)).Failure);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Client.SubmitAsync(state with { Payloads = [new(ProviderPayloadKind.PreparedInput, new string('0', 64), 9)] }, new("synthetic"u8.ToArray(), false), Limits));
        Assert.Empty(fixture.Handler.Requests);
    }

    private static HttpResponseMessage Accepted(string? location = null)
    {
        var response = Response(202); if (location != "") response.Headers.TryAddWithoutValidation("Operation-Location", location ?? OperationUrl);
        return response;
    }
    private static HttpResponseMessage Response(int status, string body = "", string type = "application/json") =>
        new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, type) };
    private sealed record ObservedRequest(string Method, Uri Uri, bool Credential, string Body, string? ContentType);
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<ObservedRequest> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new(request.Method.Method, request.RequestUri!, request.Headers.Contains("Ocp-Apim-Subscription-Key"), body, request.Content?.Headers.ContentType?.MediaType));
            return respond(request);
        }
    }
    private sealed class Fixture : IDisposable
    {
        private readonly string directory;
        public Handler Handler { get; }
        public AzureDocumentClient Client { get; }
        public Fixture(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Offline key-file tests require Unix permissions.");
            directory = Path.Combine(Path.GetTempPath(), "sd6-adi-call-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory); File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var key = Path.Combine(directory, "synthetic-key"); File.WriteAllText(key, "dummy-offline-key"); File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Handler = new(respond);
            Client = AzureDocumentClient.CreateAsync(new AzureDocumentIntelligenceOptions
            {
                Endpoint = "https://synthetic-resource.example.test", AllowedEndpointHosts = ["synthetic-resource.example.test"],
                ResourceAlias = "synthetic-resource", ApiKeyFile = key, SubmissionTimeoutSeconds = 5, RequestTimeoutSeconds = 5
            }, Handler).GetAwaiter().GetResult();
        }
        public void Dispose() { Client.Dispose(); Directory.Delete(directory, true); }
    }
}
