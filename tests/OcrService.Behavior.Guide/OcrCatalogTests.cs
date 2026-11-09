using OcrService.Application.Engines;
using UglyToad.PdfPig;

namespace OcrService.Behavior.Guide;

// Data-driven cases OCR-06..OCR-34, OCR-37 and OCR-38. Each id is one case in
// OcrCases and one row in ocr-baseline.md.
public class OcrCatalogTests
{
    public static TheoryData<string> CaseIds => OcrCases.Ids();

    [Theory]
    [MemberData(nameof(CaseIds))]
    public async Task Case_reproduces_the_paperless_baseline(string id)
    {
        var c = OcrCases.ById(id);
        var input = await Fixtures.ReadAsync(c.Fixture, c.Sha256);
        IOcrProcessor processor = GuideComposition.Create();

        var result = await processor.ProcessAsync(input, c.MimeType, c.Options);

        AssertText(c, result.Text);
        AssertArchive(c, result.Archive);
    }

    private static void AssertText(OcrCase c, string text)
    {
        if (c.EmptyText)
        {
            Assert.Equal(string.Empty, text);
        }

        if (c.NonEmptyText)
        {
            Assert.False(string.IsNullOrWhiteSpace(text), "Expected extracted text.");
        }

        var position = 0;
        foreach (var expected in c.TextInOrder ?? [])
        {
            var found = text.IndexOf(expected, position, c.Comparison);
            Assert.True(found >= 0, $"{c.Id}: expected '{expected}' after position {position}.");
            position = found + expected.Length;
        }

        foreach (var absent in c.TextAbsent ?? [])
        {
            Assert.DoesNotContain(absent, text, c.Comparison);
        }

        if (c.TextMatches is not null)
        {
            Assert.True(c.TextMatches(text), $"{c.Id}: the extracted text did not satisfy the baseline rule.");
        }
    }

    private static void AssertArchive(OcrCase c, byte[]? archive)
    {
        if (c.Archive == ArchiveExpectation.None)
        {
            Assert.Null(archive);
            return;
        }

        Assert.NotNull(archive);
        using var pdf = PdfDocument.Open(archive);
        Assert.True(pdf.NumberOfPages > 0, $"{c.Id}: the archive must be a readable PDF.");
    }
}
