using System.Globalization;
using System.Text;
using System.Text.Json;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

/// <summary>General document utilities only. The runner uses process limits, never local OCR validation or initialization.</summary>
public sealed class CloudDocumentTools
{
    private readonly DocumentProcessingOptions options;
    private readonly EngineProcessRunner runner;
    public CloudDocumentTools(DocumentProcessingOptions options)
    {
        this.options = options;
        runner = new(new EngineOptions { ProcessSessionExecutable = options.ProcessSessionExecutable,
            MaximumCapturedCharacters = OcrProtocol.MaximumEventBytes });
    }

    public async Task<T> InScratchAsync<T>(Func<string, Task<T>> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        Directory.CreateDirectory(options.ScratchRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (new DirectoryInfo(options.ScratchRoot).LinkTarget is not null) throw Invalid();
        var scratch = Path.Combine(options.ScratchRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try { return await action(scratch); }
        finally { Directory.Delete(scratch, true); }
    }

    public async Task RunAsync(string executable, IReadOnlyList<string> arguments, string scratch, CancellationToken ct)
    { _ = await CaptureAsync(executable, arguments, scratch, ct); }

    public async Task<string> CaptureAsync(string executable, IReadOnlyList<string> arguments, string scratch, CancellationToken ct)
    {
        var result = await runner.RunAsync(executable, arguments, scratch, ct);
        if (result.ExitCode != 0) throw new OcrProcessingException("processing_failed", "OCR_CLOUD_DOCUMENT_TOOL", false);
        return result.StandardOutput;
    }

    public async Task<JsonElement> InspectAsync(byte[] content, string scratch, string timeZone, CancellationToken ct)
    {
        if (content.Length < 8 || content.Length > options.MaximumPdfBytes || !content.AsSpan().StartsWith("%PDF-"u8)) throw Invalid();
        var path = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".pdf");
        await File.WriteAllBytesAsync(path, content, ct);
        var encrypted = await runner.RunAsync(options.PdfValidationExecutable, ["--is-encrypted", path], scratch, ct);
        if (encrypted.ExitCode == 0) throw new OcrProcessingException("unsupported_profile", "OCR_ENCRYPTED_INPUT", false);
        if (encrypted.ExitCode != 2) throw Invalid();
        var guard = await runner.RunAsync(options.PythonExecutable, ["-I", "-B", options.PdfAssemblyScript, "guard-pdf", path], scratch, ct);
        if (guard.ExitCode == 3) throw new OcrProcessingException("unsupported_profile", "OCR_CLOUD_SIGNED_UNQUALIFIED", false);
        if (guard.ExitCode != 0) throw Invalid();
        var check = await runner.RunAsync(options.PdfValidationExecutable, ["--check", path], scratch, ct);
        if (check.ExitCode is not (0 or 3)) throw Invalid();
        var info = await HelperAsync("pdf", path, "application/pdf", scratch, timeZone, ct);
        if (info.GetProperty("pages").GetInt32() is var pages && (pages < 1 || pages > options.MaximumPages)) throw Invalid();
        return info;
    }

    public async Task<string> ExtractPdfTextAsync(byte[] pdf, string scratch, CancellationToken ct, int? firstPage = null)
    {
        var source = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".pdf");
        var output = source + ".txt";
        await File.WriteAllBytesAsync(source, pdf, ct);
        IReadOnlyList<string> pages = firstPage is null ? [] : ["-f", firstPage.Value.ToString(CultureInfo.InvariantCulture)];
        await RunAsync(options.PdfTextExecutable, ["-q", "-layout", "-enc", "UTF-8", .. pages, source, output], scratch, ct);
        return new UTF8Encoding(false, true).GetString(await ReadAsync(output, options.MaximumTextBytes, ct));
    }

    public async Task<JsonElement> HelperAsync(string operation, string source, string media, string scratch, string zone, CancellationToken ct)
    {
        var output = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".json");
        await RunAsync(options.PythonExecutable, ["-I", "-B", options.ExtractionScript, operation, source, output, media,
            OcrProtocol.MaximumEventBytes.ToString(CultureInfo.InvariantCulture), zone], scratch, ct);
        using var parsed = JsonDocument.Parse(await ReadAsync(output, OcrProtocol.MaximumEventBytes, ct));
        return parsed.RootElement.Clone();
    }

    public async Task<byte[]> RasterizeAsync(byte[] pdf, int pages, string scratch, CancellationToken ct)
    {
        var source = Path.Combine(scratch, "force.pdf");
        await File.WriteAllBytesAsync(source, pdf, ct);
        var prefix = Path.Combine(scratch, "force-page");
        await RunAsync(options.PythonExecutable, ["-I", "-B", options.PdfAssemblyScript, "check-raster", source,
            options.RasterDpi.ToString(CultureInfo.InvariantCulture), options.MaximumDecodedPixels.ToString(CultureInfo.InvariantCulture)], scratch, ct);
        await RunAsync(options.PdfRasterExecutable, ["-r", options.RasterDpi.ToString(CultureInfo.InvariantCulture), "-png", source, prefix], scratch, ct);
        var output = Path.Combine(scratch, "force-prepared.pdf");
        await RunAsync(options.PythonExecutable, ["-I", "-B", options.PdfAssemblyScript, scratch, output,
            pages.ToString(CultureInfo.InvariantCulture), options.MaximumDecodedPixels.ToString(CultureInfo.InvariantCulture),
            options.MaximumPdfBytes.ToString(CultureInfo.InvariantCulture)], scratch, ct);
        return await ReadAsync(output, options.MaximumPdfBytes, ct);
    }

    public static async Task<byte[]> ReadAsync(string path, int maximum, CancellationToken ct)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget is not null || file.Length > maximum) throw Invalid();
        await using var input = File.OpenRead(path);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var length = await input.ReadAsync(buffer, ct);
            if (length == 0) break;
            if (output.Length + length > maximum) throw Invalid();
            output.Write(buffer, 0, length);
        }
        return output.ToArray();
    }

    public static OcrProcessingException Invalid() => new("processing_failed", "OCR_INVALID_OUTPUT", false);
}
