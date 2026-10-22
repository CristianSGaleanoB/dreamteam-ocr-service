using PactNet.Infrastructure.Outputters;
using Xunit.Abstractions;

namespace OcrService.Contract.Consumer;

internal static class PactPaths
{
    // The pact file lives in the repository so the provider verification reads
    // the same artifact the consumer generated.
    public static string PactDirectory
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcrService.sln")))
            {
                directory = directory.Parent;
            }

            return Path.Combine(
                directory?.FullName ?? throw new InvalidOperationException("OcrService.sln was not found above the test output."),
                "contracts",
                "pacts");
        }
    }
}

internal sealed class XunitPactOutput(ITestOutputHelper output) : IOutput
{
    public void WriteLine(string line) => output.WriteLine(line);
}
