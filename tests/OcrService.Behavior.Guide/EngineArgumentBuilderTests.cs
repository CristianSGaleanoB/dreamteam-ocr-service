using OcrService.Application.Engines;

namespace OcrService.Behavior.Guide;

public class EngineArgumentBuilderTests
{
    private const string Source = "/tmp/input.pdf";
    private const string Output = "/tmp/output.pdf";
    private const string Sidecar = "/tmp/output.txt";

    [Theory]
    [InlineData(1, "1-1")]
    [InlineData(3, "1-3")]
    [InlineData(10, "1-10")]
    public void PagesLimitUsesInclusiveRange(int pages, string expectedRange)
    {
        var args = Build(new OcrOptions(Pages: pages));

        var index = Array.IndexOf(args, "--pages");

        Assert.True(index >= 0, "Expected --pages argument.");
        Assert.Equal(expectedRange, args[index + 1]);
    }

    [Fact]
    public void NullPagesOmitsPagesArgument()
    {
        var args = Build(new OcrOptions(Pages: null));

        Assert.DoesNotContain("--pages", args);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void LimitedPagesOmitsSidecar(int pages)
    {
        var args = Build(new OcrOptions(Pages: pages));

        Assert.DoesNotContain("--sidecar", args);
        Assert.DoesNotContain(Sidecar, args);
    }

    [Fact]
    public void UnlimitedPagesIncludesSidecar()
    {
        var args = Build(new OcrOptions(Pages: null));

        var index = Array.IndexOf(args, "--sidecar");

        Assert.True(index >= 0, "Expected --sidecar argument.");
        Assert.Equal(Sidecar, args[index + 1]);
    }

    [Fact]
    public void SourceAndOutputAreFinalArguments()
    {
        var args = Build(new OcrOptions());

        Assert.Equal(Source, args[^2]);
        Assert.Equal(Output, args[^1]);
    }

    [Fact]
    public void AutoWithDetectedDigitalTextUsesSkipText()
    {
        var args = EngineArgumentBuilder.Build(
            new OcrOptions(Mode: OcrMode.Auto),
            Source,
            Output,
            Sidecar,
            skipTextForAuto: true);

        Assert.Contains("--skip-text", args);
        Assert.DoesNotContain("--force-ocr", args);
        Assert.DoesNotContain("--redo-ocr", args);
    }

    [Fact]
    public void AutoWithoutDetectedDigitalTextDoesNotSkipText()
    {
        var args = EngineArgumentBuilder.Build(
            new OcrOptions(Mode: OcrMode.Auto),
            Source,
            Output,
            Sidecar,
            skipTextForAuto: false);

        Assert.DoesNotContain("--skip-text", args);
    }

    private static string[] Build(OcrOptions options)
    {
        return EngineArgumentBuilder
            .Build(options, Source, Output, Sidecar)
            .ToArray();
    }
}
