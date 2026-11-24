namespace OcrService.Application.Engines;

/// <summary>The received bytes and media identity remain distinct from any engine-local rendition.</summary>
public sealed record OcrInput(byte[] Content, string MediaType);

public sealed record PreparedOcrInput(string PdfPath);
