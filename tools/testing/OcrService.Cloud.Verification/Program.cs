using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using OcrService.Infrastructure.Artifacts;
using OcrService.Infrastructure.Contracts;
using OcrService.Infrastructure.Messaging;
using OcrService.Infrastructure.Trust;
using PaperlessAcl.Contracts;
using StackExchange.Redis;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
if (args is ["--probe-database"])
{
    try
    {
        await using var connection = new Npgsql.NpgsqlConnection(configuration.GetConnectionString("OcrDb"));
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT count(*) FROM ocr_service.jobs", connection);
        _ = await command.ExecuteScalarAsync();
        Console.WriteLine("PASS: native runtime database connection");
        return 0;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(string.Join(" -> ", Chain(error)));
        return 1;
    }
}
if (args.Length != 4)
{
    Console.Error.WriteLine("Usage: OcrService.Cloud.Verification <synthetic-file> <media-type> <mode> <archive-policy>");
    return 2;
}
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(150));
try
{
    var ct = deadline.Token;
    var root = configuration["Verification:ContractsRoot"] ?? "/app/contracts";
    var selected = configuration["Verification:Provider"] ?? "azure-document-intelligence";
    if (selected is not ("local" or "azure-document-intelligence")) throw new InvalidDataException("Unknown verification provider.");
    var local = selected == "local";
    var policy = local ? string.Empty : configuration["Ocr:PolicyManifestSha256"] ?? throw new InvalidDataException();
    var contracts = new OcrEventContracts(CanonicalCatalog.Verify(root), configuration["Engine:ManifestSha256"]!,
        configuration["Engine:MultiformatManifestSha256"], local ? [] : [new(new("azure-document-intelligence", 1, policy), policy)]);
    var broker = configuration.GetSection("Broker").Get<BrokerOptions>() ?? throw new InvalidDataException();
    var trust = configuration.GetSection("Trust").Get<TrustOptions>() ?? throw new InvalidDataException();
    var storage = configuration.GetSection("Artifacts").Get<ArtifactStorageOptions>() ?? throw new InvalidDataException();
    var signer = new EventSigner(trust.SigningKeyPath, trust.KeyId, TrustParties.Acl, trust.Environment);
    var verifier = new EventVerifier(TrustKeyRegistry.Load(trust.RegistryPath, trust.RegistrySha256), trust.Environment, TrustParties.Acl);
    var input = await File.ReadAllBytesAsync(args[0], ct);
    var hash = Convert.ToHexStringLower(SHA256.HashData(input));
    var vector = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, local ? "catalog/vectors/g5.v5.json" : "catalog/vectors/g5.v6.json"), ct))!;
    var request = vector["request"]!.DeepClone();
    var id = Guid.NewGuid();
    request["request_id"] = id.ToString(); request["event_id"] = Guid.NewGuid().ToString(); request["correlation_id"] = Guid.NewGuid().ToString();
    request["snapshot"]!["engine_manifest"]!["digest"] = local ? configuration["Engine:MultiformatManifestSha256"] : policy;
    if (!local) request["snapshot"]!["execution_policy"]!["manifest_digest"] = policy;
    var options = request["snapshot"]!["effective_options"]!;
    options["mode"] = args[2]; options["languages"] = new JsonArray("eng"); options["output_type"] = configuration["Verification:OutputType"] ?? "pdf";
    options["pages"] = configuration.GetValue<int?>("Verification:Pages"); options["clean"] = "none"; options["rotate"] = false; options["deskew"] = false; options["image_dpi"] = null;
    request["snapshot"]!["document_options"]!["mail_layout"] = configuration.GetValue("Verification:MailLayout", 1);
    request["snapshot"]!["document_options"]!["file_name"] = Path.GetFileName(args[0]);
    request["snapshot"]!["document_options"]!["archive_policy"] = args[3];
    request["snapshot"]!["required_outputs"]!["archive_intent"] = args[3] is not ("never" or "text-only");
    request["options_digest"] = contracts.ReadSnapshot(request["snapshot"]!.ToJsonString()).OptionsDigest;
    request["checksum"]!["digest"] = hash;
    request["payload"]!["deadline_seconds"] = 120;
    var artifact = request["payload"]!["input"]!;
    artifact["artifact_id"] = Guid.NewGuid().ToString(); artifact["media_type"] = args[1]; artifact["byte_length"] = input.Length; artifact["digest"] = hash;
    var body = contracts.Read(request.ToJsonString());
    var control = Path.Combine(storage.Root, "ocr-control", id.ToString(), "holds");
    Directory.CreateDirectory(control);
    var inputFolder = Path.Combine(storage.Root, "ocr", id.ToString(), "processing_input");
    Directory.CreateDirectory(inputFolder);
    await File.WriteAllBytesAsync(Path.Combine(inputFolder, artifact["artifact_id"]!.GetValue<string>()), input, ct);
    var artifacts = new FileSystemArtifactStore(storage, contracts, documentOptions: new() { MaximumInputBytes = 20_971_520, MaximumTextBytes = 2_097_152 });
    await artifacts.AcquireHoldAsync(id, "standalone-verifier", ArtifactHoldRole.ServiceProcessing, ct);
    await using var connection = new ValkeyConnection(broker);
    var db = (await connection.GetAsync(ct)).GetDatabase();
    var group = "standalone-cloud-verifier";
    try { await db.StreamCreateConsumerGroupAsync(broker.OutcomeStream, group, "0-0", true).WaitAsync(ct); }
    catch (RedisServerException error) when (error.Message.StartsWith("BUSYGROUP", StringComparison.Ordinal)) { }
    using var parsed = JsonDocument.Parse(body);
    var now = DateTimeOffset.UtcNow;
    var sidecar = signer.Sign(body, "DocumentReceived", request["event_id"]!.GetValue<string>(), id.ToString(), TrustParties.Acl,
        TrustParties.Service, now, now.AddMinutes(2));
    await db.StreamAddAsync(broker.RequestStream, [new("envelope", body), new("trust", sidecar)]).WaitAsync(ct);
    while (true)
    {
        foreach (var entry in await db.StreamReadGroupAsync(broker.OutcomeStream, group, "verification", ">", 32).WaitAsync(ct))
        {
            var resultBody = entry.Values.Single(v => v.Name == "envelope").Value.ToString();
            using var result = JsonDocument.Parse(resultBody);
            if (result.RootElement.GetProperty("request_id").GetGuid() != id) continue;
            verifier.Verify(resultBody, entry.Values.Single(v => v.Name == "trust").Value.ToString(), DateTimeOffset.UtcNow, TrustParties.Service);
            contracts.ValidateOutcome(body, resultBody, 1, hash);
            var payload = result.RootElement.GetProperty("payload");
            var succeeded = result.RootElement.GetProperty("event_type").GetString() == "OcrCompleted";
            var receiptRoot = configuration["Verification:ReceiptRoot"] ?? throw new InvalidDataException();
            Directory.CreateDirectory(receiptRoot);
            await File.WriteAllTextAsync(Path.Combine(receiptRoot, id + ".candidate.json"), resultBody, ct);
            if (succeeded)
            {
                string? actualText = null;
                byte[]? actualArchive = null;
                foreach (var descriptor in new[] { payload.GetProperty("text").GetProperty("artifact"),
                    payload.GetProperty("archive").GetProperty("present").GetBoolean() ? payload.GetProperty("archive").GetProperty("artifact") : default })
                {
                    if (descriptor.ValueKind == JsonValueKind.Undefined) continue;
                    var path = Path.Combine(storage.Root, "ocr", id.ToString(), descriptor.GetProperty("role").GetString()!, descriptor.GetProperty("artifact_id").GetString()!);
                    var content = await File.ReadAllBytesAsync(path, ct);
                    contracts.VerifyArtifact(descriptor, content);
                    if (descriptor.GetProperty("role").GetString() == "text") actualText = new System.Text.UTF8Encoding(false,true).GetString(content);
                    else actualArchive = content;
                }
                if (File.Exists(args[0]+".expected.json"))
                {
                    using var expected = JsonDocument.Parse(await File.ReadAllBytesAsync(args[0]+".expected.json", ct));
                    var e = expected.RootElement;
                    var extraction = DocumentExtraction.Read(payload.GetProperty("extraction"), actualArchive is not null);
                    var pages = e.GetProperty("canonical_page_count");
                    if (extraction.SourceMediaType != e.GetProperty("media_type").GetString() ||
                        extraction.CanonicalPageCount != (pages.ValueKind == JsonValueKind.Null ? null : pages.GetInt32()) ||
                        (actualArchive is not null) != e.GetProperty("archive_required").GetBoolean()) throw new InvalidDataException("FORMAT_EVIDENCE");
                    if (e.TryGetProperty("source_frame_count", out var frames) && frames.ValueKind != JsonValueKind.Null && extraction.SourceFrameCount != frames.GetInt32())
                        throw new InvalidDataException("FRAME_EVIDENCE");
                    foreach (var text in e.GetProperty("text_contains").EnumerateArray())
                        if (actualText?.Contains(text.GetString()!, StringComparison.Ordinal) != true) throw new InvalidDataException("TEXT_EVIDENCE");
                    if (e.TryGetProperty("date", out var date) && date.ValueKind != JsonValueKind.Null &&
                        (extraction.Date is null || DateTimeOffset.Parse(extraction.Date) != DateTimeOffset.Parse(date.GetString()!))) throw new InvalidDataException("DATE_EVIDENCE");
                    foreach (var metadata in e.GetProperty("metadata").EnumerateArray())
                        if (!extraction.Metadata.Any(m => m.Key == metadata.GetProperty("key").GetString() &&
                            m.Value.Contains(metadata.GetProperty("value").GetString()!, StringComparison.Ordinal))) throw new InvalidDataException("METADATA_EVIDENCE");
                    if (actualArchive is not null)
                    {
                        var processing = configuration.GetSection(DocumentProcessingOptions.SectionName).Get<DocumentProcessingOptions>()!;
                        var tools = new CloudDocumentTools(processing);
                        var archiveText = await tools.InScratchAsync(scratch => tools.ExtractPdfTextAsync(actualArchive, scratch, ct), ct);
                        foreach (var text in e.GetProperty("archive_text_contains").EnumerateArray())
                        {
                            var expectedText = text.GetString()!;
                            var spreadsheet = args[1] is "application/vnd.ms-excel" or "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                            if (spreadsheet ? !System.Text.RegularExpressions.Regex.IsMatch(archiveText,
                                System.Text.RegularExpressions.Regex.Escape(expectedText).Replace(@"\ ", @"\s+"),
                                System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)) :
                                !archiveText.Contains(expectedText, StringComparison.Ordinal)) throw new InvalidDataException("ARCHIVE_TEXT_EVIDENCE");
                        }
                    }
                }
                if (args[2] == "off" && args[1].StartsWith("image/", StringComparison.Ordinal) && actualText != "")
                    throw new InvalidDataException("OFF_TEXT_EVIDENCE");
            }
            await using (var receipt = new FileStream(Path.Combine(receiptRoot, id + ".json"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await receipt.WriteAsync(System.Text.Encoding.UTF8.GetBytes(resultBody), ct);
                receipt.Flush(flushToDisk: true);
            }
            await db.StreamAcknowledgeAsync(broker.OutcomeStream, group, entry.Id).WaitAsync(ct);
            Console.WriteLine(JsonSerializer.Serialize(new { request_id = id, succeeded,
                safe_code = succeeded ? null : payload.GetProperty("safe_code").GetString(), provider = selected, receipt_before_ack = true }));
            return succeeded ? 0 : 1;
        }
        await Task.Delay(100, ct);
    }
}
catch (Exception error) when (error is IOException or InvalidDataException or ContractException or TrustException or OperationCanceledException)
{
    var evidenceCodes = new[] { "FORMAT_EVIDENCE", "FRAME_EVIDENCE", "TEXT_EVIDENCE", "DATE_EVIDENCE", "METADATA_EVIDENCE", "ARCHIVE_TEXT_EVIDENCE", "OFF_TEXT_EVIDENCE" };
    Console.Error.WriteLine("Cloud verification failed: " + (error is ContractException contract ? contract.Code :
        error is TrustException trustError ? trustError.Code : evidenceCodes.Contains(error.Message, StringComparer.Ordinal)
            ? error.Message : string.Join(" -> ", Chain(error))));
    return 1;
}

static IEnumerable<string> Chain(Exception error)
{
    for (Exception? current = error; current is not null; current = current.InnerException)
        yield return current.GetType().Name + (current is System.Net.Sockets.SocketException socket ? ":" + socket.SocketErrorCode : "");
}
