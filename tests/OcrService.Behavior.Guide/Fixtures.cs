using System.Security.Cryptography;

namespace OcrService.Behavior.Guide;

internal static class Fixtures
{
    // Reads a Paperless corpus file and proves the bytes are the baseline's.
    public static async Task<byte[]> ReadAsync(string filename, string sha256)
    {
        var directory = Environment.GetEnvironmentVariable("OCR_BASELINE_FIXTURES")
            ?? throw new InvalidOperationException("Set OCR_BASELINE_FIXTURES to Paperless's tests/samples/tesseract directory.");
        var input = await File.ReadAllBytesAsync(Path.Combine(directory, filename));
        Assert.Equal(sha256, Convert.ToHexStringLower(SHA256.HashData(input)));
        return input;
    }
}
