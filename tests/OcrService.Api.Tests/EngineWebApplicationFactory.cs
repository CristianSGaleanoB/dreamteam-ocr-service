using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace OcrService.Api.Tests;

public sealed class EngineWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string root = Directory.CreateTempSubdirectory("svc2-api-").FullName;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var contracts = Path.Combine(AppContext.BaseDirectory, "contracts");
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(contracts, "engine-manifest.json")))!;
        var binary = "/bin/true";
        var hash = Digest(File.ReadAllBytes(binary));
        foreach (var tool in manifest["tool_files"]!.AsObject())
        {
            tool.Value!["path"] = binary;
            tool.Value["sha256"] = hash;
        }
        var data = Path.Combine(root, "synthetic-language-data");
        File.WriteAllText(data, "synthetic startup fixture");
        manifest["language_data_path"] = data;
        manifest["language_data_digest"] = Digest(File.ReadAllBytes(data));
        var path = Path.Combine(root, "manifest.json");
        File.WriteAllText(path, manifest.ToJsonString());
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Engine:Executable"] = binary, ["Engine:PdfTextExecutable"] = binary,
                ["Engine:PdfValidationExecutable"] = binary, ["Engine:TesseractExecutable"] = binary,
                ["Engine:GhostscriptExecutable"] = binary, ["Engine:ProcessSessionExecutable"] = binary,
                ["Engine:LanguageDataPath"] = data, ["Engine:ContractsRoot"] = contracts,
                ["Engine:ManifestPath"] = path, ["Engine:ManifestSha256"] = Digest(File.ReadAllBytes(path)),
                ["Engine:ScratchRoot"] = Path.Combine(root, "scratch")
            }));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(root)) Directory.Delete(root, true);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
