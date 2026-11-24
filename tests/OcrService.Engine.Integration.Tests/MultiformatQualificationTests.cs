using System.Security.Cryptography;
using System.Text.Json;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Infrastructure.Engines;

namespace OcrService.Engine.Integration.Tests;

[Trait("Category", "RuntimeQualification")]
public sealed class MultiformatQualificationTests
{
    public static TheoryData<string> Extensions => new()
    {
        ".pdf", ".jpg", ".png", ".tif", ".tiff", ".gif", ".bmp", ".webp", ".heic", ".txt", ".csv", ".eml",
        ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".ppsx", ".odp", ".ods", ".odt", ".odg", ".rtf", ".md"
    };

    [Theory]
    [MemberData(nameof(Extensions))]
    public async Task ActualIndependentProcessingPreservesEachSyntheticFormat(string extension)
    {
        var optionsPath = Environment.GetEnvironmentVariable("OCR_MULTIFORMAT_QUALIFICATION_OPTIONS") ??
            throw new InvalidOperationException("A qualified independent runtime/options file is required; no format may be skipped or counted as passed.");
        var fixtures = Environment.GetEnvironmentVariable("OCR_MULTIFORMAT_FIXTURES") ??
            throw new InvalidOperationException("Synthetic per-format fixtures and expected results are required.");
        var settings = JsonSerializer.Deserialize<EngineOptions>(await File.ReadAllTextAsync(optionsPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.True(settings.MultiformatEnabled);
        Assert.True(OcrMyPdfEngine.ValidateConfiguration(settings));
        Assert.True(MultiformatEngine.ValidateConfiguration(settings));
        var originalPath = Path.Combine(fixtures, "document" + extension);
        var bytes = await File.ReadAllBytesAsync(originalPath);
        var digest = SHA256.HashData(bytes);
        using var expected = JsonDocument.Parse(await File.ReadAllTextAsync(originalPath + ".expected.json"));
        var data = expected.RootElement;
        var media = data.GetProperty("media_type").GetString()!;
        using var tika = Client(settings.TikaEndpoint);
        using var gotenberg = Client(settings.GotenbergEndpoint);
        var digital = media != "application/pdf" && !media.StartsWith("image/", StringComparison.Ordinal);
        using var engine = new MultiformatEngine(digital ? new DigitalOcrUnavailable() :
            new OcrMyPdfEngine(settings, new(settings)), settings, new(tika, gotenberg));
        var policy = data.GetProperty("archive_policy").GetString()!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(settings.DeadlineSeconds));
        var result = await engine.ProcessAsync(new OcrInput(bytes, media), new(ProduceArchive: policy is not ("never" or "text-only"),
            Document: new(Path.GetFileName(originalPath), "UTC", 1, policy, Guid.NewGuid().ToString())), deadline.Token);
        var evidenceRoot = Environment.GetEnvironmentVariable("OCR_MULTIFORMAT_RESULTS");
        if (!string.IsNullOrWhiteSpace(evidenceRoot))
        {
            Directory.CreateDirectory(evidenceRoot);
            var prefix = Path.Combine(evidenceRoot, "document" + extension);
            await File.WriteAllTextAsync(prefix + ".txt", result.Text, deadline.Token);
            if (result.Archive is not null) await File.WriteAllBytesAsync(prefix + ".pdf", result.Archive, deadline.Token);
            await File.WriteAllTextAsync(prefix + ".json", JsonSerializer.Serialize(new
            {
                extension, input_sha256 = Convert.ToHexStringLower(digest),
                text_sha256 = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(result.Text))),
                archive_sha256 = result.Archive is null ? null : Convert.ToHexStringLower(SHA256.HashData(result.Archive)),
                extraction = result.Extraction
            }), deadline.Token);
        }
        foreach (var marker in data.GetProperty("text_contains").EnumerateArray()) Assert.Contains(marker.GetString()!, result.Text);
        Assert.Equal(digest, SHA256.HashData(await File.ReadAllBytesAsync(originalPath)));
        Assert.NotNull(result.Extraction);
        Assert.Equal(media, result.Extraction.SourceMediaType);
        Assert.Equal(data.GetProperty("source_frame_count").ValueKind == JsonValueKind.Null ? null : data.GetProperty("source_frame_count").GetInt32(), result.Extraction.SourceFrameCount);
        Assert.Equal(data.GetProperty("canonical_page_count").ValueKind == JsonValueKind.Null ? null : data.GetProperty("canonical_page_count").GetInt32(), result.Extraction.CanonicalPageCount);
        foreach (var field in data.GetProperty("metadata").EnumerateArray())
        {
            var key = field.GetProperty("key").GetString();
            var expectedValue = field.GetProperty("value").GetString();
            Assert.Contains(result.Extraction.Metadata, item =>
            {
                if (item.Key != key) return false;
                if (item.Value == expectedValue) return true;
                if (extension != ".rtf" || key != "dc:creator") return false;
                try
                {
                    using var values = JsonDocument.Parse(item.Value);
                    return values.RootElement.ValueKind == JsonValueKind.Array
                        && values.RootElement.EnumerateArray().Any(value =>
                            value.ValueKind == JsonValueKind.String
                            && value.GetString() == expectedValue);
                }
                catch (JsonException)
                {
                    return false;
                }
            });
        }
        if (data.TryGetProperty("date", out var date)) Assert.Equal(date.ValueKind == JsonValueKind.Null ? null : date.GetString(), result.Extraction.Date);
        if (data.GetProperty("archive_required").GetBoolean())
        {
            Assert.NotNull(result.Archive);
            Assert.True(result.Archive.AsSpan().StartsWith("%PDF-"u8));
            var scratch = Directory.CreateTempSubdirectory("sd6-qualified-archive-").FullName;
            try
            {
                var archive = Path.Combine(scratch, "archive.pdf");
                var text = Path.Combine(scratch, "archive.txt");
                await File.WriteAllBytesAsync(archive, result.Archive, deadline.Token);
                var extraction = await new EngineProcessRunner(settings).RunAsync(settings.PdfTextExecutable,
                    ["-q", "-layout", "-enc", "UTF-8", archive, text], scratch, deadline.Token);
                Assert.Equal(0, extraction.ExitCode);
                var archiveText = await File.ReadAllTextAsync(text, deadline.Token);
                foreach (var marker in data.GetProperty("archive_text_contains").EnumerateArray())
                {
                    var expectedText = marker.GetString()!;
                    if (extension is ".xls" or ".xlsx")
                    {
                        Assert.Matches(
                            System.Text.RegularExpressions.Regex.Escape(expectedText)
                                .Replace(@"\ ", @"\s+"),
                            archiveText);
                    }
                    else Assert.Contains(expectedText, archiveText);
                }
            }
            finally { Directory.Delete(scratch, true); }
        }
        else Assert.Null(result.Archive);
    }

    private static HttpClient Client(string endpoint) => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
    { BaseAddress = new Uri(endpoint.TrimEnd('/') + "/"), Timeout = Timeout.InfiniteTimeSpan };

    private sealed class DigitalOcrUnavailable : IOcrEngine
    {
        public Task<OcrResult> ProcessAsync(byte[] input, OcrOptions options, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Digital document qualification must not invoke the OCR engine.");
    }
}
