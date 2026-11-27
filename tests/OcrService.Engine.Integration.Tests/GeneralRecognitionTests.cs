using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Infrastructure.Engines;

namespace OcrService.Engine.Integration.Tests;

public class GeneralRecognitionTests(OcrTestEnvironment environment) : IClassFixture<OcrTestEnvironment>
{
    [Fact]
    public async Task GeneralProfileAcceptsMultipagePdfWithoutSyntheticAllowlist()
    {
        var options = environment.Options();
        options.Profile = OcrExecutionProfile.General;
        options.SyntheticInputSha256s = [];
        environment.PinManifest(options);
        using var engine = new OcrMyPdfEngine(options, new EngineProcessRunner(options));
        var result = await engine.ProcessAsync(environment.Input("multiple.pdf"),
            new OcrOptions(Mode: OcrMode.Force), CancellationToken.None);
        Assert.True(result.Archive.AsSpan().StartsWith("%PDF-"u8));
        environment.AssertClean();
    }

    [Fact]
    public async Task GeneralProfileRejectsEncryptedPdf()
    {
        var options = environment.Options();
        options.Profile = OcrExecutionProfile.General;
        environment.PinManifest(options);
        using var engine = new OcrMyPdfEngine(options, new EngineProcessRunner(options));
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => engine.ProcessAsync(
            environment.Input("encrypted.pdf"), new OcrOptions(Mode: OcrMode.Force), CancellationToken.None));
        Assert.Equal("OCR_UNSUPPORTED_PROFILE", error.SafeCode);
        environment.AssertClean();
    }

    [Fact]
    public async Task GeneralOffPreservesOriginalPdfWithoutRunningOcr()
    {
        var options = environment.Options();
        options.Profile = OcrExecutionProfile.General;
        options.SyntheticInputSha256s = [];
        environment.PinManifest(options);

        var input = environment.Input("multiple.pdf");

        using var engine = new OcrMyPdfEngine(
            options,
            new EngineProcessRunner(options));

        var result = await engine.ProcessAsync(
            input,
            new OcrOptions(
                Mode: OcrMode.Off,
                OutputType: "pdf"),
            CancellationToken.None);

        Assert.NotNull(result.Archive);
        Assert.Equal(input, result.Archive);
        environment.AssertClean();
    }

    [Fact]
    public async Task GeneralOffWithoutArchiveReturnsNoPdf()
    {
        var options = environment.Options();
        options.Profile = OcrExecutionProfile.General;
        environment.PinManifest(options);

        using var engine = new OcrMyPdfEngine(
            options,
            new EngineProcessRunner(options));

        var result = await engine.ProcessAsync(
            environment.Input("multiple.pdf"),
            new OcrOptions(
                Mode: OcrMode.Off,
                ProduceArchive: false),
            CancellationToken.None);

        Assert.Null(result.Archive);
        environment.AssertClean();
    }

    [Fact]
    public async Task GeneralOffConvertsPdfAWithoutRecognition()
    {
        var options = environment.Options();
        options.Profile = OcrExecutionProfile.General;
        environment.PinManifest(options);

        using var engine = new OcrMyPdfEngine(
            options,
            new EngineProcessRunner(options));

        var result = await engine.ProcessAsync(
            environment.Input("multiple.pdf"),
            new OcrOptions(
                Mode: OcrMode.Off,
                OutputType: "pdfa"),
            CancellationToken.None);

        Assert.NotNull(result.Archive);
        Assert.True(result.Archive.AsSpan().StartsWith("%PDF-"u8));
        Assert.Equal("", result.Text);
        environment.AssertClean();
    }


    [Fact]
    public void ZeroMaxImagePixelsEmitsExplicitZero()
    {
        var args = EngineArgumentBuilder.Build(new OcrOptions(MaxImagePixels: 0), "in.pdf", "out.pdf", "sidecar.txt");
        var index = Array.IndexOf(args.ToArray(), "--max-image-mpixels");
        Assert.True(index >= 0);
        Assert.Equal("0", args[index + 1]);
    }

    [Fact]
    public void UndefinedExecutionProfileIsInvalid()
    {
        var options = environment.Options();
        options.Profile = (OcrExecutionProfile)99;
        Assert.False(options.IsValid());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task GeneralProfileProcessesLimitedPagesAndPreservesPdf(int pageLimit)
    {
        var options = environment.Options();
        options.Profile = OcrExecutionProfile.General;
        options.SyntheticInputSha256s = [];
        environment.PinManifest(options);

        using var engine = new OcrMyPdfEngine(
            options,
            new EngineProcessRunner(options));

        var result = await engine.ProcessAsync(
            environment.Input("multiple.pdf"),
            new OcrOptions(
                Mode: OcrMode.Force,
                Pages: pageLimit),
            CancellationToken.None);

        Assert.NotNull(result.Archive);
        Assert.True(result.Archive.AsSpan().StartsWith("%PDF-"u8));
        Assert.NotNull(result.Text);

        environment.AssertClean();
    }

    [Fact]
    public async Task GeneralProfileProcessesUnlimitedPagesWithSidecar()
    {
        var options = environment.Options();
        options.Profile = OcrExecutionProfile.General;
        options.SyntheticInputSha256s = [];
        environment.PinManifest(options);

        using var engine = new OcrMyPdfEngine(
            options,
            new EngineProcessRunner(options));

        var result = await engine.ProcessAsync(
            environment.Input("multiple.pdf"),
            new OcrOptions(
                Mode: OcrMode.Force,
                Pages: null),
            CancellationToken.None);

        Assert.NotNull(result.Archive);
        Assert.True(result.Archive.AsSpan().StartsWith("%PDF-"u8));
        Assert.NotNull(result.Text);

        environment.AssertClean();
    }

    [Fact]
    public async Task GeneralAutoRecognizesScannedPdf()
    {
        var options = environment.Options();
        options.Profile = OcrExecutionProfile.General;
        options.SyntheticInputSha256s = [];
        environment.PinManifest(options);

        using var engine = new OcrMyPdfEngine(
            options,
            new EngineProcessRunner(options));

        var result = await engine.ProcessAsync(
            environment.Input("recognition.pdf"),
            new OcrOptions(Mode: OcrMode.Auto),
            CancellationToken.None);

        Assert.NotNull(result.Archive);
        Assert.Contains(
            "Invoice 12345",
            result.Text,
            StringComparison.OrdinalIgnoreCase);

        var archiveText = await environment.ArchiveTextAsync(
            "auto-recognition.pdf",
            result.Archive);

        Assert.Contains(
            "Invoice 12345",
            archiveText,
            StringComparison.OrdinalIgnoreCase);

        environment.AssertClean();
    }

    [Fact]
    public async Task GeneralRedoPreservesExistingDigitalText()
    {
        var options = environment.Options();
        options.Profile = OcrExecutionProfile.General;
        options.SyntheticInputSha256s = [];
        environment.PinManifest(options);

        using var engine = new OcrMyPdfEngine(
            options,
            new EngineProcessRunner(options));

        var result = await engine.ProcessAsync(
            environment.Input("digital.pdf"),
            new OcrOptions(Mode: OcrMode.Redo),
            CancellationToken.None);

        Assert.NotNull(result.Archive);
        Assert.Contains(
            "Synthetic digital text",
            result.Text,
            StringComparison.OrdinalIgnoreCase);

        var archiveText = await environment.ArchiveTextAsync(
            "redo-digital.pdf",
            result.Archive);

        Assert.Contains(
            "Synthetic digital text",
            archiveText,
            StringComparison.OrdinalIgnoreCase);

        environment.AssertClean();
    }


    [Fact]
    public async Task GeneralRedoPreservesDigitalAndRecognizesScannedPages()
    {
        var options = environment.Options();
        options.Profile = OcrExecutionProfile.General;
        options.SyntheticInputSha256s = [];
        environment.PinManifest(options);

        using var engine = new OcrMyPdfEngine(
            options,
            new EngineProcessRunner(options));

        var result = await engine.ProcessAsync(
            environment.Input("mixed.pdf"),
            new OcrOptions(Mode: OcrMode.Redo),
            CancellationToken.None);

        Assert.NotNull(result.Archive);

        Assert.Contains(
            "Synthetic digital text",
            result.Text,
            StringComparison.OrdinalIgnoreCase);

        Assert.Contains(
            "Invoice 12345",
            result.Text,
            StringComparison.OrdinalIgnoreCase);

        var archiveText = await environment.ArchiveTextAsync(
            "redo-mixed.pdf",
            result.Archive);

        Assert.Contains(
            "Synthetic digital text",
            archiveText,
            StringComparison.OrdinalIgnoreCase);

        Assert.Contains(
            "Invoice 12345",
            archiveText,
            StringComparison.OrdinalIgnoreCase);

        environment.AssertClean();
    }

    [Fact]
    public async Task GeneralAutoReturnsOriginalDigitalTextWithoutArchive()
    {
        var options = environment.Options();
        options.Profile = OcrExecutionProfile.General;
        options.SyntheticInputSha256s = [];
        environment.PinManifest(options);

        using var engine = new OcrMyPdfEngine(
            options,
            new EngineProcessRunner(options));

        var input = environment.Input("digital-long.pdf");

        var result = await engine.ProcessAsync(
            input,
            new OcrOptions(
                Mode: OcrMode.Auto,
                ProduceArchive: false),
            CancellationToken.None);

        Assert.Null(result.Archive);

        Assert.Contains(
            "This synthetic digital document",
            result.Text,
            StringComparison.OrdinalIgnoreCase);

        environment.AssertClean();
    }
}
