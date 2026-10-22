using System.Net;
using PactNet;
using PactNet.Matchers;
using Xunit.Abstractions;

namespace OcrService.Contract.Consumer;

// Consumer-driven contract (US019) between the future OCR ACL adapter and ocr-service.
// Each test maps to one baseline case (OCR-01..OCR-05) from Paperless'
// `ocr-baseline.md`. Running them writes contracts/pacts/OcrAcl-OcrService.json.
public sealed class OcrAclContractTests
{
    private const string CorrelationId = "7d1c2a0e-3b54-4e9c-9a53-1f0c2d6b8e41";
    private const string Base64Pattern = "^[A-Za-z0-9+/]+={0,2}$";
    private static readonly string SampleContent = Convert.ToBase64String("sample-document-bytes"u8);
    private static readonly string SampleArchive = Convert.ToBase64String("%PDF-1.7 sample-archive"u8);

    private readonly IPactV4 _pact;

    public OcrAclContractTests(ITestOutputHelper output)
    {
        var config = new PactConfig
        {
            PactDir = PactPaths.PactDirectory,
            Outputters = [new XunitPactOutput(output)],
        };
        _pact = Pact.V4("OcrAcl", "OcrService", config);
    }

    [Fact]
    public async Task Ocr01_ImageWithTextReturnsRecognizedTextAndPdfArchive()
    {
        var http = _pact.WithHttpInteractions();
        http.UponReceiving("OCR-01: a PNG image containing text")
            .Given("a PNG image containing text is submitted")
            .WithRequest(HttpMethod.Post, "/v1/ocr")
            .WithHeader("X-Correlation-Id", CorrelationId)
            .WithJsonBody(Request("image/png"))
            .WillRespond()
            .WithStatus(HttpStatusCode.OK)
            .WithJsonBody(Success(Match.Type("This is a test document.")));

        await http.VerifyAsync(async context =>
        {
            var result = await Client(context).ExtractAsync(
                "sample-document-bytes"u8.ToArray(), "image/png", CorrelationId);

            Assert.Equal("This is a test document.", result.Text);
            Assert.NotNull(result.Archive);
            Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(result.Archive));
        });
    }

    [Fact]
    public async Task Ocr02_ScannedPdfReturnsTextAndPdfArchive()
    {
        var http = _pact.WithHttpInteractions();
        http.UponReceiving("OCR-02: a scanned multipage PDF")
            .Given("a scanned three-page PDF is submitted")
            .WithRequest(HttpMethod.Post, "/v1/ocr")
            .WithHeader("X-Correlation-Id", CorrelationId)
            .WithJsonBody(Request("application/pdf"))
            .WillRespond()
            .WithStatus(HttpStatusCode.OK)
            .WithJsonBody(Success(Match.Type("page 1\npage 2\npage 3")));

        await http.VerifyAsync(async context =>
        {
            var result = await Client(context).ExtractAsync(
                "sample-document-bytes"u8.ToArray(), "application/pdf", CorrelationId);

            Assert.Equal("page 1\npage 2\npage 3", result.Text);
            Assert.NotNull(result.Archive);
            Assert.NotEmpty(result.Archive);
        });
    }

    [Fact]
    public async Task Ocr03_ImageWithoutTextReturnsEmptyTextAndPdfArchive()
    {
        var http = _pact.WithHttpInteractions();
        http.UponReceiving("OCR-03: a PNG image without text")
            .Given("a PNG image without text is submitted")
            .WithRequest(HttpMethod.Post, "/v1/ocr")
            .WithHeader("X-Correlation-Id", CorrelationId)
            .WithJsonBody(Request("image/png"))
            .WillRespond()
            .WithStatus(HttpStatusCode.OK)
            .WithJsonBody(Success(string.Empty));

        await http.VerifyAsync(async context =>
        {
            var result = await Client(context).ExtractAsync(
                "sample-document-bytes"u8.ToArray(), "image/png", CorrelationId);

            Assert.Equal(string.Empty, result.Text);
            Assert.NotNull(result.Archive);
            Assert.NotEmpty(result.Archive);
        });
    }

    [Fact]
    public async Task Ocr04_CorruptImageIsRejectedAsInvalidInput()
    {
        var http = _pact.WithHttpInteractions();
        http.UponReceiving("OCR-04: a corrupt PNG image")
            .Given("a corrupt PNG image is submitted")
            .WithRequest(HttpMethod.Post, "/v1/ocr")
            .WithHeader("X-Correlation-Id", CorrelationId)
            .WithJsonBody(Request("image/png"))
            .WillRespond()
            .WithStatus(HttpStatusCode.UnprocessableEntity)
            .WithHeader("Content-Type", "application/problem+json")
            .WithJsonBody(Problem("urn:ocr:invalid-input", 422));

        await http.VerifyAsync(async context =>
        {
            await Assert.ThrowsAsync<OcrAclInvalidInputException>(() => Client(context).ExtractAsync(
                "sample-document-bytes"u8.ToArray(), "image/png", CorrelationId));
        });
    }

    [Fact]
    public async Task Ocr05_EngineFailureIsReportedAsEngineFailure()
    {
        var http = _pact.WithHttpInteractions();
        http.UponReceiving("OCR-05: an OCR engine failure on a valid image")
            .Given("the OCR engine fails on a valid image")
            .WithRequest(HttpMethod.Post, "/v1/ocr")
            .WithHeader("X-Correlation-Id", CorrelationId)
            .WithJsonBody(Request("image/png"))
            .WillRespond()
            .WithStatus(HttpStatusCode.InternalServerError)
            .WithHeader("Content-Type", "application/problem+json")
            .WithJsonBody(Problem("urn:ocr:engine-failure", 500));

        await http.VerifyAsync(async context =>
        {
            await Assert.ThrowsAsync<OcrAclEngineFailureException>(() => Client(context).ExtractAsync(
                "sample-document-bytes"u8.ToArray(), "image/png", CorrelationId));
        });
    }

    // Contract shapes beyond the five baseline cases. Per-document behavior (every
    // format, mode and fixture) is covered by the behavior guide, not by the pact.

    [Fact]
    public async Task Ocr30_SignedPdfReturnsTextWithoutArchive()
    {
        var http = _pact.WithHttpInteractions();
        http.UponReceiving("OCR-30: a digitally signed PDF")
            .Given("a digitally signed PDF is submitted")
            .WithRequest(HttpMethod.Post, "/v1/ocr")
            .WithHeader("X-Correlation-Id", CorrelationId)
            .WithJsonBody(Request("application/pdf"))
            .WillRespond()
            .WithStatus(HttpStatusCode.OK)
            .WithJsonBody(new
            {
                text = Match.Type("This is a digitally signed PDF"),
                archive = (object?)null,
            });

        await http.VerifyAsync(async context =>
        {
            var result = await Client(context).ExtractAsync(
                "sample-document-bytes"u8.ToArray(), "application/pdf", CorrelationId);

            Assert.Equal("This is a digitally signed PDF", result.Text);
            Assert.Null(result.Archive);
        });
    }

    [Fact]
    public async Task Ocr25_OptionsAreSentAndRestrictTheProcessedPages()
    {
        var http = _pact.WithHttpInteractions();
        http.UponReceiving("OCR-25: a scanned PDF with processing options")
            .Given("a scanned three-page PDF is submitted with options")
            .WithRequest(HttpMethod.Post, "/v1/ocr")
            .WithHeader("X-Correlation-Id", CorrelationId)
            .WithJsonBody(new
            {
                mimeType = "application/pdf",
                content = Match.Regex(SampleContent, Base64Pattern),
                options = new
                {
                    mode = "redo",
                    pages = 2,
                    produceArchive = true,
                    imageDpi = 72,
                    rotate = true,
                    deskew = false,
                    clean = "clean-final",
                    maxImagePixels = 89478485.0,
                },
            })
            .WillRespond()
            .WithStatus(HttpStatusCode.OK)
            .WithJsonBody(Success(Match.Type("page 1\npage 2")));

        await http.VerifyAsync(async context =>
        {
            var options = new OcrAclOptions(
                Mode: "redo", Pages: 2, ProduceArchive: true, ImageDpi: 72, Rotate: true,
                Deskew: false, Clean: "clean-final", MaxImagePixels: 89478485.0);

            var result = await Client(context).ExtractAsync(
                "sample-document-bytes"u8.ToArray(), "application/pdf", CorrelationId, options);

            Assert.Equal("page 1\npage 2", result.Text);
            Assert.NotNull(result.Archive);
        });
    }

    [Fact]
    public async Task Ocr36_UnsupportedMediaTypeIsRejected()
    {
        var http = _pact.WithHttpInteractions();
        http.UponReceiving("OCR-36: an unsupported media type")
            .Given("a plain text document is submitted")
            .WithRequest(HttpMethod.Post, "/v1/ocr")
            .WithHeader("X-Correlation-Id", CorrelationId)
            .WithJsonBody(Request("text/plain"))
            .WillRespond()
            .WithStatus(HttpStatusCode.UnsupportedMediaType)
            .WithHeader("Content-Type", "application/problem+json")
            .WithJsonBody(Problem("urn:ocr:unsupported-media-type", 415));

        await http.VerifyAsync(async context =>
        {
            await Assert.ThrowsAsync<OcrAclUnsupportedMediaTypeException>(() => Client(context).ExtractAsync(
                "sample-document-bytes"u8.ToArray(), "text/plain", CorrelationId));
        });
    }

    private static OcrAclClient Client(IConsumerContext context) =>
        new(new HttpClient { BaseAddress = context.MockServerUri });

    private static object Request(string mimeType) => new
    {
        mimeType,
        content = Match.Regex(SampleContent, Base64Pattern),
    };

    private static object Success(object text) => new
    {
        text,
        archive = new
        {
            mimeType = "application/pdf",
            content = Match.Regex(SampleArchive, Base64Pattern),
        },
    };

    private static object Problem(string type, int status) => new
    {
        type,
        title = Match.Type("The document could not be processed."),
        status,
    };
}
