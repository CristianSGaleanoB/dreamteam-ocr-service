using System.Diagnostics;
using System.Text.Json;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Infrastructure.Engines;

namespace OcrService.Engine.Integration.Tests;

public sealed class ProcessRunnerTests : IDisposable
{
    private readonly string scratch = Directory.CreateTempSubdirectory("svc2-runner-").FullName;
    private static EngineProcessRunner Runner(int limit = 65536) => new(new EngineOptions
        { MaximumCapturedCharacters = limit, ProcessSessionExecutable = "/usr/bin/setsid" });

    [Fact]
    public async Task ArgumentsAreLiteralAndNonzeroExitIsPreserved()
    {
        var sentinel = Path.Combine(scratch, "must-not-exist");
        var argument = $"$(touch {sentinel}); literal value";
        var result = await Runner().RunAsync("/bin/echo", [argument], scratch, CancellationToken.None);
        Assert.Equal(argument + "\n", result.StandardOutput);
        Assert.False(File.Exists(sentinel));
        var failure = await Runner().RunAsync("/bin/sh", ["-c", "exit 7"], scratch, CancellationToken.None);
        Assert.Equal(7, failure.ExitCode);
    }

    [Fact]
    public async Task MissingBinaryIsUnavailableAndRetryable()
    {
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => Runner()
            .RunAsync(Path.Combine(scratch, "missing"), [], scratch, CancellationToken.None));
        Assert.Equal("processing_failed", error.Category);
        Assert.Equal("OCR_ENGINE_UNAVAILABLE", error.SafeCode);
        Assert.True(error.Retryable);
    }

    [Theory]
    [InlineData("printf '%0100000d' 1")]
    [InlineData("printf '%0100000d' 1 >&2")]
    public async Task OutputStreamsAreBoundedAndDrainedWithoutDeadlock(string script)
    {
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => Runner(1024)
            .RunAsync("/bin/sh", ["-c", script], scratch, CancellationToken.None));
        Assert.Equal("OCR_INVALID_OUTPUT", error.SafeCode);
        Assert.False(error.Retryable);
    }

    [Fact]
    public async Task CancellationTerminatesOwnedChildTreeAndReapsRoot()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pidFile = Path.Combine(scratch, "pids");
        var run = Runner().RunAsync("/bin/sh", ["-c", $"sleep 30 & echo $$ $! > '{pidFile}'; wait"], scratch, stop.Token);
        for (var i = 0; i < 200 && !File.Exists(pidFile); i++) await Task.Delay(10);
        Assert.True(File.Exists(pidFile));
        var pids = (await File.ReadAllTextAsync(pidFile)).Trim().Split(' ').Select(int.Parse).ToArray();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(File.Exists($"/proc/{pids[0]}/stat"));
        foreach (var pid in pids)
        {
            var stat = $"/proc/{pid}/stat";
            if (File.Exists(stat)) Assert.Contains(") Z ", await File.ReadAllTextAsync(stat));
        }
    }

    [Fact]
    public async Task AlreadyCancelledStartsNoChild()
    {
        var sentinel = Path.Combine(scratch, "never-created");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner().RunAsync("/bin/touch",
            [sentinel], scratch, new CancellationToken(true)));
        Assert.False(File.Exists(sentinel));
    }

    [Fact]
    public async Task ExitedRootCannotLeaveDescendantsHoldingOutputPipesPastCancellation()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var pidFile = Path.Combine(scratch, "orphan");
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner().RunAsync("/bin/sh",
                ["-c", $"sleep 30 & echo $! > '{pidFile}'; exit 0"], scratch, stop.Token).WaitAsync(TimeSpan.FromSeconds(3)));
            var childPid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());
            if (File.Exists($"/proc/{childPid}/stat"))
                Assert.Contains(") Z ", await File.ReadAllTextAsync($"/proc/{childPid}/stat"));
        }
        finally
        {
            if (File.Exists(pidFile) && int.TryParse((await File.ReadAllTextAsync(pidFile)).Trim(), out var pid))
            {
                try { using var child = Process.GetProcessById(pid); if (!child.HasExited) child.Kill(); }
                catch (ArgumentException) { }
            }
        }
    }

    public void Dispose() => Directory.Delete(scratch, true);
}

public class EngineFailureTests(OcrTestEnvironment environment) : IClassFixture<OcrTestEnvironment>
{
    private (EngineOptions Options, string Counter) Fake(string body)
    {
        var counter = Path.Combine(environment.Root, Guid.NewGuid().ToString("N") + "-count");
        var options = environment.Options();
        options.Executable = environment.FakeEngine($"counter = pathlib.Path({JsonSerializer.Serialize(counter)})\n" +
            "n = int(counter.read_text()) + 1 if counter.exists() else 1\ncounter.write_text(str(n))\n" +
            "sidecar = pathlib.Path(sys.argv[sys.argv.index('--sidecar') + 1])\n" +
            "assert '--force-ocr' in sys.argv and sys.argv[sys.argv.index('--language') + 1] == 'eng'\n" +
            "assert sys.argv[sys.argv.index('--output-type') + 1] == 'pdf'\n" + body);
        environment.PinManifest(options);
        return (options, counter);
    }

    [Theory]
    [InlineData(2, "invalid_input", "OCR_INVALID_INPUT", false, 2)]
    [InlineData(6, "unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false, 2)]
    [InlineData(3, "processing_failed", "OCR_ENGINE_UNAVAILABLE", true, 1)]
    [InlineData(4, "processing_failed", "OCR_INVALID_OUTPUT", false, 1)]
    [InlineData(7, "processing_failed", "OCR_ENGINE_FAILED", false, 1)]
    [InlineData(15, "processing_failed", "OCR_ENGINE_FAILED", false, 1)]
    [InlineData(1, "internal_failure", "OCR_INTERNAL_ERROR", false, 1)]
    [InlineData(9, "internal_failure", "OCR_INTERNAL_ERROR", false, 1)]
    public async Task ApprovedFailuresAreExplicitAndOnlyNamedCausesRetry(int exit, string category, string code, bool retryable, int calls)
    {
        var (options, counter) = Fake($"sys.exit({exit})\n");
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => environment.Processor(options)
            .ProcessAsync(environment.Input(), "application/pdf", new(Mode: OcrMode.Force)));
        Assert.Equal(category, error.Category);
        Assert.Equal(code, error.SafeCode);
        Assert.Equal(retryable, error.Retryable);
        Assert.Equal(calls.ToString(), await File.ReadAllTextAsync(counter));
        environment.AssertClean();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(6)]
    public async Task RecoverablePrimaryErrorGetsOnlyOneForceRetry(int exit)
    {
        var (options, counter) = Fake($"if n == 1: sys.exit({exit})\n" +
            "shutil.copyfile(sys.argv[-2], sys.argv[-1])\nsidecar.write_text('Recovered text')\n");
        var result = await environment.Processor(options).ProcessAsync(environment.Input(), "application/pdf", new(Mode: OcrMode.Force));
        Assert.Equal("Recovered text", result.Text);
        Assert.Equal("2", await File.ReadAllTextAsync(counter));
        environment.AssertClean();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingOrIncompleteSidecarUsesPdfFallback(bool incomplete)
    {
        var (options, counter) = Fake("shutil.copyfile(sys.argv[-2], sys.argv[-1])\n" +
            (incomplete ? "sidecar.write_text('[OCR skipped on page 1]')\n" : ""));
        options.PdfTextExecutable = environment.FakeEngine(
            "pathlib.Path(sys.argv[-1]).write_text('' if pathlib.Path(sys.argv[-2]).name == 'input.pdf' else '  From PDF\\n  next  ')\n");
        environment.PinManifest(options);
        var result = await environment.Processor(options).ProcessAsync(environment.Input(), "application/pdf", new(Mode: OcrMode.Force));
        Assert.Equal("From PDF\nnext", result.Text);
        Assert.Equal("1", await File.ReadAllTextAsync(counter));
        environment.AssertClean();
    }

    [Fact]
    public async Task EmptyPrimaryRetriesOnceAndEmptyFallbackSucceedsWithPdf()
    {
        var (options, counter) = Fake("shutil.copyfile(sys.argv[-2], sys.argv[-1])\nsidecar.write_text(' \\t\\n')\n");
        var result = await environment.Processor(options).ProcessAsync(environment.Input(), "application/pdf", new(Mode: OcrMode.Force));
        Assert.Equal("", result.Text);
        Assert.NotNull(result.Archive);
        Assert.Equal("2", await File.ReadAllTextAsync(counter));
        environment.AssertClean();
    }

    [Theory]
    [InlineData("sidecar.write_text('text but no PDF')\n", 2097152)]
    [InlineData("pathlib.Path(sys.argv[-1]).write_text('not a PDF')\nsidecar.write_text('text')\n", 2097152)]
    [InlineData("pathlib.Path(sys.argv[-1]).write_text('%PDF-1.7\\ninvalid structure')\nsidecar.write_text('text')\n", 2097152)]
    [InlineData("shutil.copyfile(sys.argv[-2], sys.argv[-1])\nsidecar.write_text('too much text')\n", 4)]
    public async Task MissingInvalidAndOverLimitOutputsCannotBecomeSuccess(string body, int textLimit)
    {
        var (options, counter) = Fake(body);
        options.MaximumTextBytes = textLimit;
        environment.PinManifest(options);
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => environment.Processor(options)
            .ProcessAsync(environment.Input(), "application/pdf", new(Mode: OcrMode.Force)));
        Assert.Equal("OCR_INVALID_OUTPUT", error.SafeCode);
        Assert.Equal("1", await File.ReadAllTextAsync(counter));
        environment.AssertClean();
    }

    [Fact]
    public async Task ReaderNormalizationAlsoAppliesToActualSidecarIo()
    {
        var (options, _) = Fake("shutil.copyfile(sys.argv[-2], sys.argv[-1])\nsidecar.write_bytes(b'\\xff\\xfe' + ' left\\x00right\\n  next '.encode('utf-16-le'))\n");
        var result = await environment.Processor(options).ProcessAsync(environment.Input(), "application/pdf", new(Mode: OcrMode.Force));
        Assert.Equal("leftright\nnext", result.Text);
        environment.AssertClean();
    }

    [Fact]
    public async Task DeadlineDoesNotGainAnotherAttemptOrFreshBudget()
    {
        var (options, counter) = Fake("time.sleep(30)\n");
        options.DeadlineSeconds = 2;
        environment.PinManifest(options);
        var elapsed = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => environment.Processor(options)
            .ProcessAsync(environment.Input(), "application/pdf", new(Mode: OcrMode.Force)));
        Assert.Equal("deadline_exceeded", error.Category);
        Assert.Equal("OCR_DEADLINE_EXCEEDED", error.SafeCode);
        Assert.False(error.Retryable);
        Assert.Equal("1", await File.ReadAllTextAsync(counter));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(8));
        environment.AssertClean();
    }

    [Fact]
    public async Task CallerCancellationDuringEngineExecutionCleansScratchAndDoesNotBecomeTimeout()
    {
        var (options, counter) = Fake("time.sleep(30)\n");
        using var stop = new CancellationTokenSource();
        var run = environment.Processor(options).ProcessAsync(environment.Input(), "application/pdf", new(Mode: OcrMode.Force), stop.Token);
        for (var i = 0; i < 500 && !File.Exists(counter); i++) await Task.Delay(10);
        Assert.True(File.Exists(counter));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal("1", await File.ReadAllTextAsync(counter));
        environment.AssertClean();
    }

    [Fact]
    public async Task BinaryDisappearingAfterQualificationIsUnavailable()
    {
        var (options, _) = Fake("sys.exit(7)\n");
        var processor = environment.Processor(options);
        File.Delete(options.Executable);
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => processor.ProcessAsync(environment.Input(), "application/pdf", new(Mode: OcrMode.Force)));
        Assert.Equal("OCR_ENGINE_UNAVAILABLE", error.SafeCode);
        Assert.True(error.Retryable);
        environment.AssertClean();
    }

    [Fact]
    public async Task ConfiguredConcurrencyPreventsOverlappingEngineExecutions()
    {
        var lockFile = JsonSerializer.Serialize(Path.Combine(environment.Root, "exclusive-engine"));
        var (options, _) = Fake($"lock = pathlib.Path({lockFile})\n" +
            "fd = os.open(lock, os.O_CREAT | os.O_EXCL | os.O_WRONLY)\ntime.sleep(0.2)\nos.close(fd)\nlock.unlink()\n" +
            "shutil.copyfile(sys.argv[-2], sys.argv[-1])\nsidecar.write_text('serialized')\n");
        var processor = environment.Processor(options);
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => processor.ProcessAsync(environment.Input(), "application/pdf", new(Mode: OcrMode.Force))));
        Assert.All(results, result => Assert.Equal("serialized", result.Text));
        environment.AssertClean();
    }

    [Fact]
    public void ConfigurationAndManifestRejectInvalidValuesAndTampering()
    {
        Assert.True(OcrMyPdfEngine.ValidateConfiguration(environment.Options()));
        foreach (var deadline in new[] { 0, -1, 1801, double.NaN })
        {
            var options = environment.Options();
            options.DeadlineSeconds = deadline;
            Assert.False(OcrMyPdfEngine.ValidateConfiguration(options));
        }
        var changed = environment.Options();
        changed.MaximumConcurrency = 0;
        Assert.False(OcrMyPdfEngine.ValidateConfiguration(changed));
        changed = environment.Options();
        changed.MaximumTextBytes = 0;
        Assert.False(OcrMyPdfEngine.ValidateConfiguration(changed));
        changed = environment.Options();
        changed.ScratchRoot = "/";
        Assert.False(OcrMyPdfEngine.ValidateConfiguration(changed));
        changed = environment.Options();
        changed.DeadlineSeconds = 121;
        Assert.False(OcrMyPdfEngine.ValidateConfiguration(changed));
        changed = environment.Options();
        File.AppendAllText(changed.ManifestPath, " ");
        Assert.False(OcrMyPdfEngine.ValidateConfiguration(changed));
        changed = environment.Options();
        changed.SyntheticInputSha256s = ["not a digest"];
        Assert.False(OcrMyPdfEngine.ValidateConfiguration(changed));
    }
}
