using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;

namespace OcrService.Infrastructure.Engines;

/// <summary>Exit status and bounded standard output from an owned utility or local engine process.</summary>
/// <param name="ExitCode">Observed process exit code.</param>
/// <param name="StandardOutput">Bounded captured standard output; standard error is drained without returning its content.</param>
public sealed record EngineProcessResult(int ExitCode, string StandardOutput);

/// <summary>Runs bounded external tools in a separate process session with cooperative descendant termination.</summary>
/// <param name="options">Local engine profile, utility locations and finite process limits.</param>
public sealed class EngineProcessRunner(EngineOptions options)
{
    /// <summary>Invokes a tool without a shell, bounds captured output and terminates its owned process group on cancellation or overflow.</summary>
    /// <remarks>Arguments use ArgumentList. TMPDIR is confined to the workspace and engine parallelism is fixed to one thread/job by the surrounding adapters. Caller cancellation propagates after process cleanup; output overflow becomes OCR_INVALID_OUTPUT. Exit codes 126/127 indicate an unavailable tool.</remarks>
    /// <param name="executable">Absolute path to the measured tool executable.</param>
    /// <param name="arguments">Individual process arguments passed without a shell.</param>
    /// <param name="workingDirectory">Private workspace also used as the process temporary directory.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the process exit code and bounded captured standard output.</returns>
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

        // Drains one redirected stream, retaining only requested output and canceling the process when its character limit is exceeded.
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

    /// <summary>Sends the selected Unix signal to the owned process-group identifier through libc.</summary>
    /// <param name="processGroupId">Owned Unix process group targeted for cleanup.</param>
    /// <param name="signal">Unix signal used to terminate the owned process group.</param>
    /// <returns>The libc kill return status; zero means the signal request succeeded.</returns>
    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillProcessGroup(int processGroupId, int signal);
}
