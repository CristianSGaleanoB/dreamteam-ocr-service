using OcrService.Application.Engines;

namespace OcrService.Behavior.Guide;

// OCR-39..OCR-43: option-to-engine rules, from Paperless' TestOcrmypdfParameters.
// Only the combinations the baseline covers are specified; others are open.
public class OcrEngineParametersTests
{
    [Fact]
    public void Ocr39_CleanNoneEnablesNeitherCleanSwitch()
    {
        var parameters = OcrEngineParameters.From(new OcrOptions(Clean: OcrClean.None));

        Assert.False(parameters.Clean);
        Assert.False(parameters.CleanFinal);
    }

    [Fact]
    public void Ocr40_CleanEnablesCleanOnly()
    {
        var parameters = OcrEngineParameters.From(new OcrOptions(Clean: OcrClean.Clean));

        Assert.True(parameters.Clean);
        Assert.False(parameters.CleanFinal);
    }

    [Fact]
    public void Ocr41_CleanFinalInAutoModeEnablesCleanFinalOnly()
    {
        var parameters = OcrEngineParameters.From(new OcrOptions(OcrMode.Auto, Clean: OcrClean.CleanFinal));

        Assert.True(parameters.CleanFinal);
        Assert.False(parameters.Clean);
    }

    [Fact]
    public void Ocr41_CleanFinalInRedoModeFallsBackToClean()
    {
        var parameters = OcrEngineParameters.From(new OcrOptions(OcrMode.Redo, Clean: OcrClean.CleanFinal));

        Assert.True(parameters.Clean);
        Assert.False(parameters.CleanFinal);
    }

    [Theory]
    [InlineData(OcrMode.Auto, true, true)]
    [InlineData(OcrMode.Redo, true, false)]
    [InlineData(OcrMode.Auto, false, false)]
    public void Ocr42_DeskewOnlyAppliesInAutoMode(OcrMode mode, bool deskew, bool expected)
    {
        var parameters = OcrEngineParameters.From(new OcrOptions(mode, Deskew: deskew));

        Assert.Equal(expected, parameters.Deskew);
    }

    [Fact]
    public void Ocr43_PositiveMaxImagePixelsIsConvertedToMegapixels()
    {
        var parameters = OcrEngineParameters.From(new OcrOptions(MaxImagePixels: 1_000_001.0));

        Assert.NotNull(parameters.MaxImageMegapixels);
        Assert.InRange(parameters.MaxImageMegapixels.Value, 0.9999, 1.0001);
    }

    [Fact]
    public void Ocr43_NegativeMaxImagePixelsIsOmitted()
    {
        var parameters = OcrEngineParameters.From(new OcrOptions(MaxImagePixels: -1_000_001.0));

        Assert.Null(parameters.MaxImageMegapixels);
    }
}
