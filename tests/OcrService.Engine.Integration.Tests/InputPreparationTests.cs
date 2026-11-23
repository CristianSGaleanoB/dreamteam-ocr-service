using System.Security.Cryptography;
using System.Text.Json;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Infrastructure.Engines;

namespace OcrService.Engine.Integration.Tests;

public sealed class InputPreparationTests
{
    [Fact]
    public async Task PreparationRegistryAcceptsAnImplementedCapabilityWithoutChangingCoreRouting()
    {
        var implementation = new TestPreparation();
        var registry = new InputPreparation([implementation]);
        var input = new OcrInput([1, 2], "image/x-test-capability");
        Assert.True(registry.Supports(input.MediaType));
        Assert.False(registry.Supports("image/png"));
        var prepared = await registry.PrepareAsync(input, new(), "/scratch", CancellationToken.None);
        Assert.Same(input, implementation.Input);
        Assert.Equal("/scratch/prepared.pdf", prepared.PdfPath);
        await Assert.ThrowsAsync<OcrProcessingException>(() => registry.PrepareAsync(input with { MediaType = "image/png" },
            new(), "/scratch", CancellationToken.None));
        Assert.Throws<ArgumentException>(() => new InputPreparation([implementation, implementation]));
    }

    [Fact]
    public async Task PdfPreparationPreservesBytesAndDoesNotInvokeImageTools()
    {
        var scratch = Directory.CreateTempSubdirectory("sd6-pdf-preparation-").FullName;
        try
        {
            var original = "%PDF-test unchanged input"u8.ToArray();
            var result = await new PdfInputPreparation().PrepareAsync(new(original, "application/pdf"), new(), scratch, CancellationToken.None);
            Assert.Equal(original, await File.ReadAllBytesAsync(result.PdfPath));
        }
        finally { Directory.Delete(scratch, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImageAdapterRunsBoundedPreparationAndPreservesReceivedBytes(bool corrupt)
    {
        var scratch = Directory.CreateTempSubdirectory("sd6-jpeg-adapter-").FullName;
        try
        {
            using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "contracts/catalog/vectors/g5.v4.json")));
            var bytes = corrupt ? new byte[] { 0xff, 0xd8, 0xff, 0 } :
                Convert.FromBase64String(vector.RootElement.GetProperty("input_content_base64").GetString()!);
            var digest = SHA256.HashData(bytes);
            var settings = new EngineOptions
            {
                PreparationExecutable = Environment.GetEnvironmentVariable("OCR_PREPARATION_TEST_PYTHON") ?? "/opt/ocr/bin/python",
                PreparationScript = Path.Combine(AppContext.BaseDirectory, "Engines/prepare_image.py"),
                ProcessSessionExecutable = "/usr/bin/setsid", MaximumDecodedPixels = 4_000_000,
                MaximumPages = 10, MaximumPdfBytes = 2_000_000, MaximumCapturedCharacters = 4096
            };
            var preparation = new ImageInputPreparation(settings, new EngineProcessRunner(settings));
            if (corrupt)
            {
                var error = await Assert.ThrowsAsync<OcrProcessingException>(() => preparation.PrepareAsync(
                    new(bytes, "image/jpeg"), new(), scratch, CancellationToken.None));
                Assert.Equal("OCR_INVALID_INPUT", error.SafeCode);
            }
            else
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var result = await preparation.PrepareAsync(new(bytes, "image/jpeg"), new(), scratch, deadline.Token);
                Assert.True((await File.ReadAllBytesAsync(result.PdfPath)).AsSpan().StartsWith("%PDF-"u8));
            }
            Assert.Equal(digest, SHA256.HashData(bytes));
        }
        finally { Directory.Delete(scratch, true); }
    }

    private sealed class TestPreparation : IOcrInputPreparation
    {
        public IReadOnlyCollection<string> MediaTypes { get; } = ["image/x-test-capability"];
        public OcrInput? Input;
        public Task<PreparedOcrInput> PrepareAsync(OcrInput input, OcrOptions options, string scratch, CancellationToken cancellationToken)
        {
            Input = input;
            return Task.FromResult(new PreparedOcrInput(Path.Combine(scratch, "prepared.pdf")));
        }
    }
}
