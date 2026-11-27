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
    /// <summary>Provider-neutral paths and finite document utility limits.</summary>
    private readonly DocumentProcessingOptions options;
    /// <summary>Bounded process runner configured without local OCR engine validation.</summary>
    private readonly EngineProcessRunner runner;
    /// <summary>Creates the independent utility runner from document-processing paths and bounded output capture.</summary>
    /// <param name="options">Provider-neutral document limits and dedicated conversion/extraction dependencies.</param>
    public CloudDocumentTools(DocumentProcessingOptions options)
    {
        this.options = options;
        runner = new(new EngineOptions { ProcessSessionExecutable = options.ProcessSessionExecutable,
            MaximumCapturedCharacters = OcrProtocol.MaximumEventBytes });
    }

    /// <summary>Runs an operation inside a private Linux workspace and removes that workspace in finally.</summary>
    /// <remarks>The caller supplies cancellation to delegated work. Cleanup uses synchronous directory deletion and can propagate a cleanup failure; the workspace is not a public artifact or durable checkpoint.</remarks>
    /// <param name="action">Operation receiving the private workspace path; the workspace is removed after completion.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <typeparam name="T">Result type returned by the owned boundary.</typeparam>
    /// <returns>A task yielding the value returned by the operation executed inside this owned boundary.</returns>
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

    /// <summary>Runs one bounded utility process and requires a successful exit status.</summary>
    /// <param name="executable">Absolute path to the measured tool executable.</param>
    /// <param name="arguments">Individual process arguments passed without a shell.</param>
    /// <param name="scratch">Caller-owned private processing workspace.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    public async Task RunAsync(string executable, IReadOnlyList<string> arguments, string scratch, CancellationToken ct)
    { _ = await CaptureAsync(executable, arguments, scratch, ct); }

    /// <summary>Returns captured utility output after requiring successful process completion.</summary>
    /// <param name="executable">Absolute path to the measured tool executable.</param>
    /// <param name="arguments">Individual process arguments passed without a shell.</param>
    /// <param name="scratch">Caller-owned private processing workspace.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding captured bounded utility standard output after a successful exit.</returns>
    public async Task<string> CaptureAsync(string executable, IReadOnlyList<string> arguments, string scratch, CancellationToken ct)
    {
        var result = await runner.RunAsync(executable, arguments, scratch, ct);
        if (result.ExitCode != 0) throw new OcrProcessingException("processing_failed", "OCR_CLOUD_DOCUMENT_TOOL", false);
        return result.StandardOutput;
    }

    /// <summary>Checks PDF size, header, encryption, signature policy, structure and page bounds before returning helper evidence.</summary>
    /// <param name="content">Exact content bytes consumed by this operation.</param>
    /// <param name="scratch">Caller-owned private processing workspace.</param>
    /// <param name="timeZone">Saved document time zone for date interpretation.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the cloned bounded JSON preparation report produced by the helper.</returns>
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

    /// <summary>Extracts bounded UTF-8 PDF text, optionally beginning after the recognized page selection.</summary>
    /// <param name="pdf">Prepared or original PDF bytes inspected by the bounded utility.</param>
    /// <param name="scratch">Caller-owned private processing workspace.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <param name="firstPage">Optional one-based first page for extraction of an unselected document tail.</param>
    /// <returns>A task yielding bounded strict UTF-8 text extracted from the selected PDF pages.</returns>
    public async Task<string> ExtractPdfTextAsync(byte[] pdf, string scratch, CancellationToken ct, int? firstPage = null)
    {
        var source = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".pdf");
        var output = source + ".txt";
        await File.WriteAllBytesAsync(source, pdf, ct);
        IReadOnlyList<string> pages = firstPage is null ? [] : ["-f", firstPage.Value.ToString(CultureInfo.InvariantCulture)];
        await RunAsync(options.PdfTextExecutable, ["-q", "-layout", "-enc", "UTF-8", .. pages, source, output], scratch, ct);
        return new UTF8Encoding(false, true).GetString(await ReadAsync(output, options.MaximumTextBytes, ct));
    }

    /// <summary>Invokes the bounded extraction helper and returns an independently owned JSON report.</summary>
    /// <param name="operation">Bounded helper operation selected by the caller.</param>
    /// <param name="source">Private source stream or path owned by the current operation.</param>
    /// <param name="media">Declared original media identity.</param>
    /// <param name="scratch">Caller-owned private processing workspace.</param>
    /// <param name="zone">Time zone applied to source dates lacking offsets.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the cloned bounded JSON preparation report produced by the helper.</returns>
    public async Task<JsonElement> HelperAsync(string operation, string source, string media, string scratch, string zone, CancellationToken ct)
    {
        var output = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".json");
        await RunAsync(options.PythonExecutable, ["-I", "-B", options.ExtractionScript, operation, source, output, media,
            OcrProtocol.MaximumEventBytes.ToString(CultureInfo.InvariantCulture), zone], scratch, ct);
        using var parsed = JsonDocument.Parse(await ReadAsync(output, OcrProtocol.MaximumEventBytes, ct));
        return parsed.RootElement.Clone();
    }

    /// <summary>Checks decoded-pixel capacity, rasterizes PDF pages and assembles an image-only recognition rendition.</summary>
    /// <param name="pdf">Prepared or original PDF bytes inspected by the bounded utility.</param>
    /// <param name="pages">Expected positive page count of the prepared PDF.</param>
    /// <param name="scratch">Caller-owned private processing workspace.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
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

    /// <summary>Reads bounded private utility output while rejecting a missing file or symbolic link.</summary>
    /// <param name="path">Private file path read or measured by this operation.</param>
    /// <param name="maximum">Maximum accepted output or response size, in bytes.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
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

    /// <summary>Creates the stable invalid-output processing failure.</summary>
    /// <returns>A stable safe processing failure without untrusted response content.</returns>
    public static OcrProcessingException Invalid() => new("processing_failed", "OCR_INVALID_OUTPUT", false);
}
