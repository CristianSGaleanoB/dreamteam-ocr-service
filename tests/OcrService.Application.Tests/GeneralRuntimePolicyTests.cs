using OcrService.Application.Configuration;

namespace OcrService.Application.Tests;

public sealed class GeneralRuntimePolicyTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("invalid", false)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", false)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]
    public void SyntheticHashesAreValidatedOnlyForSyntheticExecution(string? digest, bool syntheticValid)
    {
        var options = new EngineOptions
        {
            Profile = OcrExecutionProfile.General,
            Executable = "/engine/ocr", PdfTextExecutable = "/engine/text", PdfValidationExecutable = "/engine/qpdf",
            TesseractExecutable = "/engine/tesseract", GhostscriptExecutable = "/engine/gs", ProcessSessionExecutable = "/engine/setsid",
            LanguageDataPath = "/engine/eng", ScratchRoot = "/scratch/ocr", ContractsRoot = "/contracts",
            ManifestPath = "/contracts/engine.json", ManifestSha256 = new string('a', 64), DeadlineSeconds = 120,
            MaximumConcurrency = 1, MaximumTextBytes = 1000, MaximumPdfBytes = 1000, MaximumCapturedCharacters = 1000,
            SyntheticInputSha256s = digest is null ? null! : [digest]
        };
        Assert.True(options.IsValid());
        options.ManifestSha256 = "invalid";
        Assert.False(options.IsValid());
        options.ManifestSha256 = new string('a', 64);
        options.MaximumInputBytes = 0;
        Assert.False(options.IsValid());
        options.MaximumInputBytes = 1000;
        options.Profile = OcrExecutionProfile.I7Synthetic;
        Assert.Equal(syntheticValid, options.IsValid());
    }

    [Fact]
    public void ImagePreparationRequiresGeneralProfileExplicitPathsAndFinitePixelBudget()
    {
        var options = new EngineOptions
        {
            Executable = "/engine/ocr", PdfTextExecutable = "/engine/text", PdfValidationExecutable = "/engine/qpdf",
            TesseractExecutable = "/engine/tesseract", GhostscriptExecutable = "/engine/gs", ProcessSessionExecutable = "/engine/setsid",
            LanguageDataPath = "/engine/eng", ScratchRoot = "/scratch/ocr", ContractsRoot = "/contracts",
            ManifestPath = "/contracts/engine.json", ManifestSha256 = new string('a', 64), DeadlineSeconds = 120,
            MaximumConcurrency = 1, MaximumTextBytes = 1000, MaximumPdfBytes = 1000, MaximumCapturedCharacters = 1000
        };
        Assert.True(options.IsValid());
        options.ImagePreparationEnabled = true;
        Assert.False(options.IsValid());
        options.Profile = OcrExecutionProfile.General;
        options.PreparationExecutable = "/engine/python";
        options.PreparationScript = "/engine/prepare.py";
        Assert.False(options.IsValid());
        options.MaximumDecodedPixels = 1_000_000;
        Assert.True(options.IsValid());
        options.Profile = OcrExecutionProfile.I7Synthetic;
        Assert.False(options.IsValid());
    }

    private static BrokerOptions Broker() => new()
    {
        Endpoint = "broker:6380", Username = "worker",
        PasswordFile = "/private/worker", CertificateAuthorityFile = "/private/ca.crt", ServerName = "broker",
        RequestStream = "requests", OutcomeStream = "outcomes", DeadLetterStream = "quarantine",
        RequestGroup = "workers", ConsumerName = "worker-one"
    };

    [Fact]
    public void GeneralBrokerRetainsBoundedRoleAndTlsInputsWithoutIsolationLabels()
    {
        var options = Broker();
        Assert.True(options.IsValid());
        options.CertificateAuthorityFile = "";
        Assert.False(options.IsValid());
        options = Broker();
        options.BatchSize = 0;
        Assert.False(options.IsValid());
    }

    [Fact]
    public void PlaintextTestExceptionRequiresExplicitSyntheticEnrollmentAndFiniteLimits()
    {
        var options = new DatabaseOptions { ConnectionString = "synthetic placeholder" };
        Assert.True(options.HasValidLimits());
        options.AllowUnencryptedIsolatedDatabase = true;
        Assert.False(options.HasValidLimits());
        options.IsolatedSynthetic = true;
        Assert.True(options.HasValidLimits());
        options.MaximumPoolSize = 0;
        Assert.False(options.HasValidLimits());
    }
}
