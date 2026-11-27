using OcrService.Application.Engines;

namespace OcrService.Engine.Integration.Tests;

public class OcrRecognitionTests(OcrTestEnvironment environment) : IClassFixture<OcrTestEnvironment>
{
    [Theory]
    [InlineData("recognition.pdf", false)]
    [InlineData("blank.pdf", true)]
    public async Task RealLocalRecognitionReturnsRequiredValidOutputs(string filename, bool empty)
    {
        var options = environment.Options();
        environment.VerifySnapshot(options);
        var result = await environment.Processor(options)
            .ProcessAsync(environment.Input(filename), "application/pdf", new(Mode: OcrMode.Force));
        if (empty) Assert.Equal("", result.Text);
        else
        {
            Assert.Contains("SD6 OCR COMPATIBILITY", result.Text);
            Assert.Contains("Synthetic test document.", result.Text);
            Assert.Contains("12345", result.Text);
        }
        Assert.NotNull(result.Archive);
        Assert.True(result.Archive.AsSpan().StartsWith("%PDF-"u8));
        var archiveText = await environment.ArchiveTextAsync(filename, result.Archive);
        if (empty) Assert.Equal("", archiveText);
        else Assert.Contains("12345", archiveText);
        environment.ExportResult(filename, result, archiveText);
        environment.AssertClean();
    }

    [Theory]
    [InlineData("multiple.pdf", "OCR_UNSUPPORTED_PROFILE")]
    [InlineData("signed.pdf", "OCR_UNSUPPORTED_PROFILE")]
    [InlineData("encrypted.pdf", "OCR_UNSUPPORTED_PROFILE")]
    [InlineData("digital.pdf", "OCR_UNSUPPORTED_PROFILE")]
    [InlineData("corrupt.pdf", "OCR_INVALID_INPUT")]
    public async Task PhysicalInputOutsideOcrCannotReachOcr(string filename, string code)
    {
        var options = environment.Options();
        options.Executable = environment.FakeEngine("raise RuntimeError('OCR must not execute')\n");
        environment.PinManifest(options);
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => environment.Processor(options)
            .ProcessAsync(environment.Input(filename), "application/pdf", new(Mode: OcrMode.Force)));
        Assert.Equal(code, error.SafeCode);
        environment.AssertClean();
    }

    [Fact]
    public async Task MissingSyntheticAllowlistRefusesAdmission()
    {
        var options = environment.Options();
        options.SyntheticInputSha256s = [];
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => environment.Processor(options)
            .ProcessAsync(environment.Input(), "application/pdf", new(Mode: OcrMode.Force)));
        Assert.Equal("OCR_UNSUPPORTED_PROFILE", error.SafeCode);
        environment.AssertClean();
    }
}
