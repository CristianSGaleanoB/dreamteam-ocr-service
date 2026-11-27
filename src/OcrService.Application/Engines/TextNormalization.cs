using System.Text;
using System.Text.RegularExpressions;

namespace OcrService.Application.Engines;

/// <summary>Decodes and normalizes extracted text using the explicit legacy-compatible whitespace set.</summary>
public static class TextNormalization
{
    /// <summary>Pattern for horizontal whitespace collapsed without removing line boundaries.</summary>
    private const string Horizontal = "[\\u0009\\u000B\\u000C\\u001C-\\u0020\\u0085\\u00A0\\u1680\\u2000-\\u200A\\u2028\\u2029\\u202F\\u205F\\u3000]";
    /// <summary>Explicit characters stripped from normalized text boundaries.</summary>
    private static readonly char[] Whitespace = ['\t', '\n', '\v', '\f', '\r', '\u001c', '\u001d', '\u001e', '\u001f',
        ' ', '\u0085', '\u00a0', '\u1680', '\u2000', '\u2001', '\u2002', '\u2003', '\u2004', '\u2005',
        '\u2006', '\u2007', '\u2008', '\u2009', '\u200a', '\u2028', '\u2029', '\u202f', '\u205f', '\u3000'];
    /// <summary>Bounded expression that collapses horizontal whitespace runs.</summary>
    private static readonly Regex Collapse = new($"({Horizontal}+)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    /// <summary>Bounded expression that removes horizontal indentation following line breaks.</summary>
    private static readonly Regex Leading = new($"([\\n\\r]+)({Horizontal}+)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    /// <summary>Bounded expression that removes final horizontal whitespace.</summary>
    private static readonly Regex Trailing = new($"({Horizontal}+)$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Decodes BOM-marked UTF-16 or UTF-8, falls back to replacement UTF-8 on malformed input and removes NUL characters.</summary>
    /// <param name="raw">Encoded text bytes returned by the extraction tool.</param>
    /// <returns>Decoded text with NULs removed and the implemented malformed-encoding fallback.</returns>
    public static string Decode(ReadOnlySpan<byte> raw)
    {
        Encoding encoding = new UTF8Encoding(false, true);
        var skip = 0;
        if (raw.StartsWith(new byte[] { 255, 254 }))
        {
            encoding = new UnicodeEncoding(false, false, true);
            skip = 2;
        }
        else if (raw.StartsWith(new byte[] { 254, 255 }))
        {
            encoding = new UnicodeEncoding(true, false, true);
            skip = 2;
        }
        else if (raw.StartsWith(new byte[] { 239, 187, 191 }))
        {
            skip = 3;
        }
        string text;
        try { text = encoding.GetString(raw[skip..]); }
        catch (DecoderFallbackException) { text = Encoding.UTF8.GetString(raw); }
        return text.Replace("\0", "", StringComparison.Ordinal);
    }

    /// <summary>Collapses horizontal whitespace, removes boundary whitespace and preserves remaining line breaks.</summary>
    /// <param name="text">Extracted text to normalize.</param>
    /// <returns>Text normalized only by this component's explicit whitespace rules.</returns>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var collapsed = Collapse.Replace(text, " ");
        var leading = Leading.Replace(collapsed, "$1");
        return Trailing.Replace(leading, "").Trim(Whitespace).Replace('\0', ' ');
    }
}
