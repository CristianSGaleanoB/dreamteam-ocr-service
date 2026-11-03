using System.Text.Json;
using System.Text.Json.Nodes;
using OcrService.EventContract.Tests.Fixtures;

namespace OcrService.EventContract.Tests;

public sealed class OcrEventContractTests
{
    [Fact]
    public void Local_v1_examples_conform_to_their_strict_schemas()
    {
        using var receivedSchema = EventContractFixture.ReadSchema("document-received.v1");
        using var received = EventContractFixture.ReadExample("document-received");
        using var completedSchema = EventContractFixture.ReadSchema("ocr-completed.v1");
        using var completed = EventContractFixture.ReadExample("ocr-completed");

        Assert.Empty(EventContractValidator.Validate(receivedSchema.RootElement, received.RootElement));
        Assert.Empty(EventContractValidator.Validate(completedSchema.RootElement, completed.RootElement));
    }

    [Fact]
    public void Claim_check_events_preserve_job_and_correlation_identity()
    {
        using var received = EventContractFixture.ReadExample("document-received");
        using var completed = EventContractFixture.ReadExample("ocr-completed");

        Assert.Equal("ocr.document-received", received.RootElement.GetProperty("eventType").GetString());
        Assert.Equal("ocr.completed", completed.RootElement.GetProperty("eventType").GetString());
        Assert.Equal("1.0", received.RootElement.GetProperty("schemaVersion").GetString());
        Assert.Equal("1.0", completed.RootElement.GetProperty("schemaVersion").GetString());
        Assert.Equal(received.RootElement.GetProperty("jobId").GetString(), completed.RootElement.GetProperty("jobId").GetString());
        Assert.Equal(received.RootElement.GetProperty("correlationId").GetString(), completed.RootElement.GetProperty("correlationId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(received.RootElement.GetProperty("payload").GetProperty("objectKey").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(received.RootElement.GetProperty("payload").GetProperty("checksum").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(completed.RootElement.GetProperty("payload").GetProperty("archiveObjectKey").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(completed.RootElement.GetProperty("payload").GetProperty("archiveChecksum").GetString()));
    }

    [Theory]
    [InlineData("content")]
    [InlineData("documentBytes")]
    public void Document_received_rejects_inline_document_bytes(string propertyName)
    {
        using var schema = EventContractFixture.ReadSchema("document-received.v1");
        using var example = EventContractFixture.ReadExample("document-received");
        using var message = WithPayloadProperty(example.RootElement, propertyName, JsonValue.Create("base64-document")!);

        var errors = EventContractValidator.Validate(schema.RootElement, message.RootElement);

        Assert.Contains(errors, error => error.Contains($"$.payload.{propertyName}", StringComparison.Ordinal));
    }

    [Fact]
    public void Completed_rejects_an_inline_archive_body()
    {
        using var schema = EventContractFixture.ReadSchema("ocr-completed.v1");
        using var example = EventContractFixture.ReadExample("ocr-completed");
        using var message = WithPayloadProperty(example.RootElement, "archive", JsonNode.Parse("""{ "content": "base64-archive" }""")!);

        var errors = EventContractValidator.Validate(schema.RootElement, message.RootElement);

        Assert.Contains(errors, error => error.Contains("$.payload.archive", StringComparison.Ordinal));
    }

    [Fact]
    public void Document_received_rejects_the_wrong_primitive_type()
    {
        using var schema = EventContractFixture.ReadSchema("document-received.v1");
        using var example = EventContractFixture.ReadExample("document-received");
        using var message = WithPayloadProperty(example.RootElement, "sizeBytes", JsonValue.Create("22926")!);

        var errors = EventContractValidator.Validate(schema.RootElement, message.RootElement);

        Assert.Contains(errors, error => error.Contains("$.payload.sizeBytes", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("SUCCESS")]
    [InlineData("EMPTY_TEXT")]
    [InlineData("CORRUPT")]
    [InlineData("UNSUPPORTED")]
    [InlineData("TIMEOUT")]
    public void Completed_accepts_each_supported_success_or_failure_outcome(string outcome)
    {
        using var schema = EventContractFixture.ReadSchema("ocr-completed.v1");
        using var example = EventContractFixture.ReadExample("ocr-completed");
        using var message = WithPayloadProperty(example.RootElement, "outcome", JsonValue.Create(outcome)!);

        Assert.Empty(EventContractValidator.Validate(schema.RootElement, message.RootElement));
    }

    [Fact]
    public void Completed_rejects_an_unknown_failure_outcome()
    {
        using var schema = EventContractFixture.ReadSchema("ocr-completed.v1");
        using var example = EventContractFixture.ReadExample("ocr-completed");
        using var message = WithPayloadProperty(example.RootElement, "outcome", JsonValue.Create("ENGINE_FAILURE")!);

        var errors = EventContractValidator.Validate(schema.RootElement, message.RootElement);

        Assert.Contains(errors, error => error.Contains("$.payload.outcome", StringComparison.Ordinal));
    }

    private static JsonDocument WithPayloadProperty(JsonElement message, string propertyName, JsonNode value)
    {
        var copy = JsonNode.Parse(message.GetRawText())!.AsObject();
        copy["payload"]!.AsObject()[propertyName] = value;
        return JsonDocument.Parse(copy.ToJsonString());
    }
}
