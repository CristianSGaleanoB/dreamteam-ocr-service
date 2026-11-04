using System.Text.Json;

namespace OcrService.EventContract.Tests.Fixtures;

internal static class EventContractFixture
{
    private const string ContractsDirectory = "contracts/events";

    public static JsonDocument ReadSchema(string name) => Read(Path.Combine(ContractsDirectory, $"{name}.schema.json"));

    public static JsonDocument ReadExample(string name) => Read(Path.Combine(ContractsDirectory, "examples", $"{name}.example.json"));

    private static JsonDocument Read(string relativePath) => JsonDocument.Parse(File.ReadAllText(Path.Combine(OcrServiceRoot(), relativePath)));

    private static string OcrServiceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcrService.sln")))
        {
            directory = directory.Parent;
        }

        var ocrServiceRoot = directory?.FullName
            ?? throw new InvalidOperationException("OcrService.sln was not found above the test output.");
        return ocrServiceRoot;
    }
}
