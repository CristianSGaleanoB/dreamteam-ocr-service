namespace OcrService.Application.Configuration;

public sealed class AzureConfigurationUpdate
{
    public required Guid OperationId { get; set; }
    public required long ExpectedRevision { get; set; }
    public required string Endpoint { get; set; } = "";
    public string? ApiKey { get; set; }
    public required bool Authorized { get; set; }
}
public sealed record AzureConfigurationStatus(long Revision, bool Configured, bool Authorized,
    string? PolicyDigest, string Endpoint, string[] PolicyDigests);
public sealed class AzureConfigurationConflict : Exception;
public sealed class AzureConfigurationInvalid : Exception;

/// <summary>Service-owned credential configuration without document or result authority.</summary>
public interface IAzureConfigurationAdministration
{
    Task<AzureConfigurationStatus> ReadAsync(CancellationToken cancellationToken);
    Task<AzureConfigurationStatus> UpdateAsync(AzureConfigurationUpdate update, string actor,
        Guid correlationId, CancellationToken cancellationToken);
}
