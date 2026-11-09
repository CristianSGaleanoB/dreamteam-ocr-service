using System.Text;
using System.Text.RegularExpressions;

namespace OcrService.Application.Engines;

public static class TextNormalization
{
    private const string Horizontal = "[\\u0009\\u000B\\u000C\\u001C-\\u0020\\u0085\\u00A0\\u1680\\u2000-\\u200A\\u2028\\u2029\\u202F\\u205F\\u3000]";
    private static readonly char[] Whitespace = ['\t', '\n', '\v', '\f', '\r', '\u001c', '\u001d', '\u001e', '\u001f',
        ' ', '\u0085', '\u00a0', '\u1680', '\u2000', '\u2001', '\u2002', '\u2003', '\u2004', '\u2005',
        '\u2006', '\u2007', '\u2008', '\u2009', '\u200a', '\u2028', '\u2029', '\u202f', '\u205f', '\u3000'];
    private static readonly Regex Collapse = new($"({Horizontal}+)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex Leading = new($"([\\n\\r]+)({Horizontal}+)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex Trailing = new($"({Horizontal}+)$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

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

    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var collapsed = Collapse.Replace(text, " ");
        var leading = Leading.Replace(collapsed, "$1");
        return Trailing.Replace(leading, "").Trim(Whitespace).Replace('\0', ' ');
    }
}
