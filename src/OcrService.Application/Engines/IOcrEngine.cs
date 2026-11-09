namespace OcrService.Application.Engines;

/// <summary>Executes already validated G5 options and returns processing outputs without applying document state.</summary>
public interface IOcrEngine
{
    Task<OcrResult> ProcessAsync(byte[] input, OcrOptions options, CancellationToken cancellationToken);
}
