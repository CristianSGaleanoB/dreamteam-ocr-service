using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;

namespace OcrService.Infrastructure.Engines;

public sealed record EngineProcessResult(int ExitCode, string StandardOutput);

public sealed class EngineProcessRunner(EngineOptions options)
{
    public async Task<EngineProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments,
        string workingDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(executable))
            throw new OcrProcessingException("processing_failed", "OCR_ENGINE_UNAVAILABLE", true);
        using var overflow = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var exceeded = 0;
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(options.ProcessSessionExecutable)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true, WorkingDirectory = workingDirectory,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            }
        };
        process.StartInfo.ArgumentList.Add("--wait");
        process.StartInfo.ArgumentList.Add(executable);
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.StartInfo.Environment["TMPDIR"] = workingDirectory;
        process.StartInfo.Environment["OMP_THREAD_LIMIT"] = "1";
        process.StartInfo.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        process.StartInfo.Environment["LC_ALL"] = "C.UTF-8";
        try { process.Start(); }
        catch (Win32Exception error)
        {
            throw new OcrProcessingException("processing_failed", "OCR_ENGINE_UNAVAILABLE", true, error);
        }

        async Task<string> DrainAsync(StreamReader reader, bool capture)
        {
            var text = new StringBuilder();
            var buffer = new char[4096];
            long total = 0;
            while (true)
            {
                int count;
                try { count = await reader.ReadAsync(buffer.AsMemory(), overflow.Token); }
                catch (OperationCanceledException) { return text.ToString(); }
                if (count == 0) return text.ToString();
                total += count;
                if (total > options.MaximumCapturedCharacters)
                {
                    Interlocked.Exchange(ref exceeded, 1);
                    overflow.Cancel();
                }
                else if (capture) text.Append(buffer, 0, count);
            }
        }

        var stdout = DrainAsync(process.StandardOutput, true);
        var stderr = DrainAsync(process.StandardError, false);
        try
        {
            await process.WaitForExitAsync(overflow.Token);
            await Task.WhenAll(stdout, stderr).WaitAsync(overflow.Token);
            overflow.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (KillProcessGroup(-process.Id, 9) != 0 && Marshal.GetLastPInvokeError() != 3)
                    throw new IOException("Unable to terminate the owned engine process group.");
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
            cancellationToken.ThrowIfCancellationRequested();
            throw new OcrProcessingException("processing_failed", "OCR_INVALID_OUTPUT", false);
        }
        if (Volatile.Read(ref exceeded) != 0)
            throw new OcrProcessingException("processing_failed", "OCR_INVALID_OUTPUT", false);
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode is 126 or 127)
            throw new OcrProcessingException("processing_failed", "OCR_ENGINE_UNAVAILABLE", true);
        return new EngineProcessResult(process.ExitCode, await stdout);
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillProcessGroup(int processGroupId, int signal);
}
