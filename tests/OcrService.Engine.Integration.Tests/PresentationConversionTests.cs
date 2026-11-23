using System.IO.Compression;
using System.Net;
using System.Text;
using System.Xml.Linq;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Infrastructure.Engines;

namespace OcrService.Engine.Integration.Tests;

public sealed class PresentationConversionTests
{
    private const string Presentation = "application/vnd.openxmlformats-officedocument.presentationml.presentation";
    private const string Slideshow = "application/vnd.openxmlformats-officedocument.presentationml.slideshow";
    private const string ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

    [Theory]
    [InlineData(Presentation)]
    [InlineData(Slideshow)]
    public async Task PrefixedContentTypesArePreparedOnlyForConversionAndOriginalPartsArePreserved(string media)
    {
        var input = Package($"<ct:Types xmlns:ct='{ContentTypes}'><ct:Override PartName='/ppt/presentation.xml' ContentType='{Presentation}.main+xml'/></ct:Types>");
        var original = input.ToArray();
        var converted = await ConversionInput(input, media);
        Assert.Equal(original, input);
        using var source = new ZipArchive(new MemoryStream(original));
        using var result = new ZipArchive(new MemoryStream(converted));
        Assert.Equal(source.Entries.Select(e => e.FullName), result.Entries.Select(e => e.FullName));
        foreach (var entry in source.Entries.Where(e => e.FullName != "[Content_Types].xml"))
            Assert.Equal(Read(entry), Read(result.GetEntry(entry.FullName)!));
        var before = XDocument.Load(new MemoryStream(Read(source.GetEntry("[Content_Types].xml")!)));
        var after = XDocument.Load(new MemoryStream(Read(result.GetEntry("[Content_Types].xml")!)));
        Assert.Equal(before.Root!.Name, after.Root!.Name);
        Assert.Equal(before.Root.Elements().Select(e => (e.Name, string.Join("|", e.Attributes().Where(a => !a.IsNamespaceDeclaration)))),
            after.Root.Elements().Select(e => (e.Name, string.Join("|", e.Attributes().Where(a => !a.IsNamespaceDeclaration)))));
        Assert.Equal(ContentTypes, after.Root.GetDefaultNamespace().NamespaceName);
        Assert.DoesNotContain("<ct:Types", Encoding.UTF8.GetString(Read(result.GetEntry("[Content_Types].xml")!)));
    }

    [Theory]
    [InlineData(Presentation)]
    [InlineData(Slideshow)]
    [InlineData("application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    public async Task OrdinaryPresentationsAndOtherOfficeFormatsKeepExactConversionBytes(string media)
    {
        var xml = media is Presentation or Slideshow
            ? $"<Types xmlns='{ContentTypes}'><Default Extension='xml' ContentType='application/xml'/></Types>"
            : $"<ct:Types xmlns:ct='{ContentTypes}'/>";
        var input = Package(xml);
        Assert.Equal(input, await ConversionInput(input, media));
    }

    [Theory]
    [InlineData("<wrong/>")]
    [InlineData("<broken")]
    [InlineData("<!DOCTYPE Types [<!ENTITY x 'synthetic'>]><Types/>")]
    public void InvalidManifestFailsWithoutInventingASuccess(string xml)
    {
        var error = Assert.Throws<OcrProcessingException>(() => PresentationConversionInput.Prepare(Package(xml), Presentation, 2_000_000, CancellationToken.None));
        Assert.Equal("OCR_INVALID_INPUT", error.SafeCode);
        Assert.False(error.Retryable);
    }

    [Fact]
    public void DuplicateManifestAndCompressedXmlBeyondTheExistingInputBudgetFail()
    {
        var xml = $"<ct:Types xmlns:ct='{ContentTypes}'/>";
        var duplicate = Package(xml, true);
        var expanded = Package($"<ct:Types xmlns:ct='{ContentTypes}'>" + new string(' ', 100_000) + "</ct:Types>");
        foreach (var input in new[] { duplicate, expanded })
        {
            var error = Assert.Throws<OcrProcessingException>(() => PresentationConversionInput.Prepare(input, Presentation, 10_000, CancellationToken.None));
            Assert.Equal("OCR_INVALID_INPUT", error.SafeCode);
            Assert.False(error.Retryable);
        }
    }

    [Fact]
    public void PreparationRetainsInputBudgetAndCancellation()
    {
        var input = Package($"<ct:Types xmlns:ct='{ContentTypes}'/>");
        Assert.Throws<OcrProcessingException>(() => PresentationConversionInput.Prepare(input, Presentation, input.Length - 1, CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => PresentationConversionInput.Prepare(input, Presentation, 2_000_000, cancelled.Token));
    }

    [Theory]
    [InlineData(400, false)]
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(503, true)]
    public async Task HttpFailureClassificationAndSingleAttemptArePreserved(int status, bool retryable)
    {
        var calls = 0;
        using var http = new HttpClient(new RecordingHttp(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
        })) { BaseAddress = new("https://synthetic.invalid/") };
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => new DocumentDependencies(http, http)
            .ConvertOfficeAsync([1], Presentation, "pdf", 10000, CancellationToken.None, "ce2e962c-3300-4bdc-b9c8-352bfe6330cf"));
        Assert.Equal("OCR_ENGINE_UNAVAILABLE", error.SafeCode);
        Assert.Equal(retryable, error.Retryable);
        Assert.Equal(1, calls);
    }

    private static byte[] Package(string xml, bool duplicate = false)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("[Content_Types].xml").Open())) writer.Write(xml);
            if (duplicate)
                using (var writer = new StreamWriter(zip.CreateEntry("[Content_Types].xml").Open())) writer.Write(xml);
            using (var writer = new StreamWriter(zip.CreateEntry("ppt/slides/slide1.xml").Open())) writer.Write("synthetic slide bytes");
            using (var writer = new StreamWriter(zip.CreateEntry("ppt/_rels/presentation.xml.rels").Open())) writer.Write("synthetic relationships");
        }
        return bytes.ToArray();
    }

    private static byte[] Read(ZipArchiveEntry entry)
    {
        using var output = new MemoryStream();
        using var input = entry.Open();
        input.CopyTo(output);
        return output.ToArray();
    }

    private static async Task<byte[]> ConversionInput(byte[] input, string media)
    {
        byte[]? converted = null;
        using var http = new HttpClient(new RecordingHttp(async request =>
        {
            if (request.Method == HttpMethod.Put)
            {
                Assert.Equal(input, await request.Content!.ReadAsByteArrayAsync());
                return new(HttpStatusCode.OK) { Content = new StringContent("[{\"Content-Type\":\"" + media + "\",\"X-TIKA:content\":\"synthetic text\"}]") };
            }
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            converted = await form.First(c => c.Headers.ContentDisposition!.Name!.Trim('"') == "files").ReadAsByteArrayAsync();
            return new(HttpStatusCode.ServiceUnavailable);
        })) { BaseAddress = new("https://synthetic.invalid/") };
        var root = Directory.CreateTempSubdirectory("sd6-presentation-test-").FullName;
        try
        {
            var settings = new EngineOptions { MultiformatEnabled = true, ScratchRoot = root,
                MaximumConcurrency = 1, DeadlineSeconds = 30, MaximumInputBytes = 2_000_000,
                MaximumPdfBytes = 2_000_000, MaximumTextBytes = 1_000_000 };
            using var engine = new MultiformatEngine(new RejectOcr(), settings, new(http, http));
            var error = await Assert.ThrowsAsync<OcrProcessingException>(() => engine.ProcessAsync(new OcrInput(input, media),
                new(ProduceArchive: true, Document: new("synthetic.pptx", "UTC", 1, "required", "ce2e962c-3300-4bdc-b9c8-352bfe6330cf")), CancellationToken.None));
            Assert.Equal("OCR_ENGINE_UNAVAILABLE", error.SafeCode);
            Assert.True(error.Retryable);
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
            return Assert.IsType<byte[]>(converted);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class RecordingHttp(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    private sealed class RejectOcr : IOcrEngine
    {
        public Task<OcrResult> ProcessAsync(byte[] input, OcrOptions options, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Presentation conversion must not invoke OCR.");
    }
}
