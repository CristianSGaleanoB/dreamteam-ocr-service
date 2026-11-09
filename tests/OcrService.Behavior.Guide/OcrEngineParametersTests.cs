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

    // SVC-1 edge cases from paperless-ngx/src/paperless/parsers/tesseract.py:303-318,368-380.

    [Theory]
    [InlineData(OcrMode.Force, true, true)]
    [InlineData(OcrMode.Force, false, false)]
    [InlineData(OcrMode.Off, true, true)]
    [InlineData(OcrMode.Redo, false, false)]
    public void Svc1_DeskewAppliesInEveryModeExceptRedo(OcrMode mode, bool deskew, bool expected)
    {
        var parameters = OcrEngineParameters.From(new OcrOptions(mode, Deskew: deskew));

        Assert.Equal(expected, parameters.Deskew);
    }

    [Theory]
    [InlineData(OcrMode.Force)]
    [InlineData(OcrMode.Off)]
    public void Svc1_CleanFinalOutsideRedoEnablesCleanFinalOnly(OcrMode mode)
    {
        var parameters = OcrEngineParameters.From(new OcrOptions(mode, Clean: OcrClean.CleanFinal));

        Assert.True(parameters.CleanFinal);
        Assert.False(parameters.Clean);
    }

    [Fact]
    public void Svc1_CleanInRedoModeEnablesCleanOnly()
    {
        var parameters = OcrEngineParameters.From(new OcrOptions(OcrMode.Redo, Clean: OcrClean.Clean));

        Assert.True(parameters.Clean);
        Assert.False(parameters.CleanFinal);
    }

    [Fact]
    public void Svc1_ZeroMaxImagePixelsIsPassedAsZeroToDisableTheLimit()
    {
        var parameters = OcrEngineParameters.From(new OcrOptions(MaxImagePixels: 0.0));

        Assert.Equal(0.0, parameters.MaxImageMegapixels);
    }

    [Fact]
    public void Svc1_MaxImagePixelsAreDividedByOneMillion()
    {
        var parameters = OcrEngineParameters.From(new OcrOptions(MaxImagePixels: 2_500_000.0));

        Assert.Equal(2.5, parameters.MaxImageMegapixels);
    }

    [Fact]
    public void Svc1_UnsetMaxImagePixelsIsOmitted()
    {
        var parameters = OcrEngineParameters.From(new OcrOptions());

        Assert.Null(parameters.MaxImageMegapixels);
    }

    [Fact]
    public void Svc1_UndefinedModeIsRejected()
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => OcrEngineParameters.From(new OcrOptions((OcrMode)99)));

        Assert.Equal("options", exception.ParamName);
    }

    [Fact]
    public void Svc1_UndefinedCleanIsRejected()
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => OcrEngineParameters.From(new OcrOptions(Clean: (OcrClean)99)));

        Assert.Equal("options", exception.ParamName);
    }

    [Fact]
    public void Svc1_NullOptionsAreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => OcrEngineParameters.From(null!));
    }
}
