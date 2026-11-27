namespace OcrService.Application.Engines;

/// <summary>The received bytes and media identity remain distinct from any engine-local rendition.</summary>
/// <param name="Content">Original document bytes; the declared media type is carried separately.</param>
/// <param name="MediaType">Declared media type kept separate from prepared renditions.</param>
public sealed record OcrInput(byte[] Content, string MediaType);

/// <summary>Path to the private PDF rendition; ownership of its workspace remains with the caller.</summary>
/// <param name="PdfPath">Path to the private prepared PDF.</param>
public sealed record PreparedOcrInput(string PdfPath);
