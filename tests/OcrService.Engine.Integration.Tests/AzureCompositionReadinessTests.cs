using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;
using PaperlessAcl.Contracts;

namespace OcrService.Engine.Integration.Tests;

public sealed class AzureCompositionReadinessTests
{
    private static DocumentProcessingOptions Limits() => new() { MaximumInputBytes = 1024, MaximumTextBytes = 1024 };

    [Theory]
    [InlineData("text/plain")]
    [InlineData("text/csv")]
    [InlineData("application/csv")]
    [InlineData("text/markdown")]
    public void TextFamilyPreservesOriginalAndUsesNeitherAzureNorLocalEngine(string media)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOcrEngine>(_ => throw new InvalidOperationException("Local OCR must never be resolved."));
        services.AddSingleton<IOcrProcessor>(_ => throw new InvalidOperationException("Local processing must never be resolved."));
        services.AddSingleton(Limits());
        services.AddTransient<CloudDocumentPreparation>();
        using var provider = services.BuildServiceProvider();
        var input = Encoding.UTF8.GetBytes(" \tSynthetic text\n\0next line\n");
        var original = input.ToArray();
        var result = provider.GetRequiredService<CloudDocumentPreparation>().PrepareText(new(input, media), new(ProduceArchive: false));
        Assert.Equal(original, input);
        Assert.Equal(" \tSynthetic text\nnext line\n", result.Text);
        Assert.Null(result.Archive);
        Assert.NotNull(result.Extraction);
        Assert.Equal(media, result.Extraction.SourceMediaType);
        Assert.Equal("text_extraction", result.Extraction.Method);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Extraction));
        Assert.Equal(JsonSerializer.Serialize(result.Extraction), JsonSerializer.Serialize(DocumentExtraction.Read(json.RootElement, false)));
    }

    public static IEnumerable<object[]> TextSamples()
    {
        yield return [Encoding.UTF8.GetBytes("# Synthetic invoice\n")];
        yield return [new byte[] { 239, 187, 191 }.Concat(Encoding.UTF8.GetBytes("España 中文\n")).ToArray()];
        yield return [Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("UTF16 日本\0\n")).ToArray()];
        yield return [Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes("UTF16\n")).ToArray()];
        yield return [new byte[] { 255, 254, 65 }];
        yield return [new byte[] { 0xED, 0xA0, 0x80, 0xFF, 0x61 }];
        yield return [new byte[] { 0 }];
    }

    [Theory]
    [MemberData(nameof(TextSamples))]
    public async Task NeutralDecoderMatchesUnchangedHelperWithoutLocalOcrRuntime(byte[] bytes)
    {
        var directory = Directory.CreateTempSubdirectory("adi-text-characterization-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.txt");
            var output = Path.Combine(directory, "evidence.json");
            await File.WriteAllBytesAsync(original, bytes);
            var script = Path.Combine(AppContext.BaseDirectory, "Engines", "process_multiformat.py");
            Assert.True(File.Exists(script), "The unchanged provider-neutral extraction helper must be packaged.");
            Assert.True(File.Exists("/usr/bin/python3"), "Characterization needs system stdlib Python, not a local OCR environment.");
            using var process = new Process { StartInfo = new("/usr/bin/python3")
                { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true } };
            foreach (var arg in new[] { "-I", "-B", script, "extract", original, output, "text/plain", "65536", "UTC" })
                process.StartInfo.ArgumentList.Add(arg);
            process.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(timeout.Token); }
            finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
            Assert.Equal(0, process.ExitCode);
            using var evidence = JsonDocument.Parse(await File.ReadAllBytesAsync(output));
            var result = new CloudDocumentPreparation(Limits()).PrepareText(new(bytes, "text/plain"), new(ProduceArchive: false));
            Assert.Equal(evidence.RootElement.GetProperty("text").GetString(), result.Text);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void TextCannotFabricateAnArchiveOrPretendOtherFormatsWerePrepared()
    {
        var preparation = new CloudDocumentPreparation(Limits());
        var archiveError = Assert.Throws<OcrProcessingException>(() => preparation.PrepareText(new([65], "text/plain"), new()));
        Assert.Equal("unsupported_profile", archiveError.Category);
        Assert.Throws<OcrProcessingException>(() => preparation.PrepareText(new([65], "application/pdf"), new(ProduceArchive: false)));
    }

    [Fact]
    public void InputAndDecodedTextBoundsAreCheckedIndependently()
    {
        var preparation = new CloudDocumentPreparation(new() { MaximumInputBytes = 8, MaximumTextBytes = 2 });
        Assert.Equal("invalid_input", Assert.Throws<OcrProcessingException>(() =>
            preparation.PrepareText(new(new byte[9], "text/plain"), new(ProduceArchive: false))).Category);
        Assert.Equal("invalid_input", Assert.Throws<OcrProcessingException>(() =>
            preparation.PrepareText(new([], "text/plain"), new(ProduceArchive: false))).Category);
        var expanded = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("中")).ToArray();
        Assert.Equal("processing_failed", Assert.Throws<OcrProcessingException>(() =>
            preparation.PrepareText(new(expanded, "text/plain"), new(ProduceArchive: false))).Category);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-1, 1)]
    public void InvalidNeutralLimitsCannotSilentlyUseLocalConfiguration(int input, int text) =>
        Assert.Throws<ArgumentException>(() => new CloudDocumentPreparation(new() { MaximumInputBytes = input, MaximumTextBytes = text }));
}
