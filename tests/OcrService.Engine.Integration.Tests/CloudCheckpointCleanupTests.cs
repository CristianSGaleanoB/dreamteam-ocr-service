using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Infrastructure.Artifacts;
using PaperlessAcl.Contracts;

namespace OcrService.Engine.Integration.Tests;

public sealed class CloudCheckpointCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupRequiresBothDurableOutputsWithTheirTerminalHashes(bool tamper)
    {
        var root = Directory.CreateTempSubdirectory("cloud-cleanup-").FullName;
        try
        {
            var catalog = Path.Combine(AppContext.BaseDirectory, "contracts/catalog");
            var vector = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(catalog, "vectors/g5.v6.json")))!;
            var pin = vector["policy_manifest_digest"]!.GetValue<string>();
            var contracts = OcrEventContracts.ForCloud(catalog, [new(new("azure-document-intelligence", 1, pin),
                vector["cloud_engine_digest"]!.GetValue<string>())]);
            var outcome = vector["completed"]!;
            var key = new JobKey(Guid.Parse(outcome["request_id"]!.GetValue<string>()), outcome["attempt_generation"]!.GetValue<long>());
            outcome["payload"]!["text"] = new JsonObject { ["representation"] = "artifact", ["artifact"] = new JsonObject
                { ["artifact_id"] = Guid.NewGuid().ToString(), ["role"] = "text", ["media_type"] = "text/plain" } };
            var text = outcome["payload"]!["text"]!["artifact"]!;
            var pdf = outcome["payload"]!["archive"]!["artifact"]!;
            foreach (var (descriptor, bytes) in new[] { (text, "synthetic text"u8.ToArray()),
                (pdf, Convert.FromBase64String(vector["archive_content_base64"]!.GetValue<string>())) })
            {
                descriptor["byte_length"] = bytes.Length;
                descriptor["digest"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
                var folder = Path.Combine(root, "ocr", key.RequestId.ToString(), descriptor["role"]!.GetValue<string>());
                Directory.CreateDirectory(folder);
                await File.WriteAllBytesAsync(Path.Combine(folder, descriptor["artifact_id"]!.GetValue<string>()), bytes);
            }
            if (tamper)
                await File.WriteAllBytesAsync(Path.Combine(root, "ocr", key.RequestId.ToString(), "text", text["artifact_id"]!.GetValue<string>()),
                    "different text"u8.ToArray());
            var verifier = new CloudCheckpointCleanupVerifier(new() { Root = root }, contracts,
                new() { MaximumInputBytes = 100000, MaximumTextBytes = 100000, MaximumPdfBytes = 100000 });
            Assert.Equal(!tamper, await verifier.VerifyAsync(key, outcome.ToJsonString(), [], CancellationToken.None));
            File.Delete(Path.Combine(root, "ocr", key.RequestId.ToString(), "working_archive", pdf["artifact_id"]!.GetValue<string>()));
            Assert.False(await verifier.VerifyAsync(key, outcome.ToJsonString(), [], CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }
}
