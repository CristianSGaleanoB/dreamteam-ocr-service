using System.Text;
using OcrService.Application.Engines;

namespace OcrService.Application.Tests;

public class TextNormalizationTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData(" \t\r\n\u001c\u001f\u0085\u00a0\u3000", "")]
    [InlineData("  first\t\tword \r\n  next\n\n  line  ", "first word \r\nnext\n\nline")]
    [InlineData("left\0right", "left right")]
    [InlineData("a\u001c\u001d\u001e\u001fb", "a b")]
    [InlineData("a\u200bb\ufeffc", "a\u200bb\ufeffc")]
    [InlineData("e\u0301", "e\u0301")]
    public void OrderedLegacyRulesArePreserved(string? input, string expected) =>
        Assert.Equal(expected, TextNormalization.Normalize(input));

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf8bom")]
    [InlineData("utf16le")]
    [InlineData("utf16be")]
    public void ReaderHonorsBomAndRemovesNulBeforeNormalization(string name)
    {
        var encoding = name switch
        {
            "utf16le" => Encoding.Unicode,
            "utf16be" => Encoding.BigEndianUnicode,
            "utf8bom" => new UTF8Encoding(true),
            _ => new UTF8Encoding(false)
        };
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(" left\0right\r\n  next ")).ToArray();
        Assert.Equal(" leftright\r\n  next ", TextNormalization.Decode(bytes));
        Assert.Equal("leftright\r\nnext", TextNormalization.Normalize(TextNormalization.Decode(bytes)));
    }

    [Fact]
    public void InvalidUtf8UsesReplacementAndInvalidUtf16FallsBackToRawUtf8()
    {
        Assert.Equal("a\ufffdb", TextNormalization.Decode([97, 255, 98]));
        Assert.Equal("\ufffd\ufffda", TextNormalization.Decode([255, 254, 97]));
    }

    [Theory]
    [InlineData(9)] [InlineData(11)] [InlineData(12)] [InlineData(28)] [InlineData(29)]
    [InlineData(30)] [InlineData(31)] [InlineData(32)] [InlineData(133)] [InlineData(160)]
    [InlineData(5760)] [InlineData(8192)] [InlineData(8193)] [InlineData(8194)]
    [InlineData(8195)] [InlineData(8196)] [InlineData(8197)] [InlineData(8198)]
    [InlineData(8199)] [InlineData(8200)] [InlineData(8201)] [InlineData(8202)]
    [InlineData(8232)] [InlineData(8233)] [InlineData(8239)] [InlineData(8287)] [InlineData(12288)]
    public void PythonWhitespaceCodepointsAreExplicit(int codepoint) =>
        Assert.Equal("a b", TextNormalization.Normalize($"{(char)codepoint}a{(char)codepoint}{(char)codepoint}b{(char)codepoint}"));
}
