namespace OcrService.Application.Configuration;

/// <summary>Service-owned PostgreSQL connection, lease and outbox limits.</summary>
public sealed class DatabaseOptions
{
    /// <summary>Database connection configuration; callers must never expose its content in diagnostics.</summary>
    public string ConnectionString { get; set; } = "";
    /// <summary>Expected non-owner runtime database role.</summary>
    public string RuntimeRole { get; set; } = "";
    /// <summary>Maximum database command duration, in seconds.</summary>
    public int CommandTimeoutSeconds { get; set; } = 30;
    /// <summary>Maximum database connection wait, in seconds.</summary>
    public int ConnectionTimeoutSeconds { get; set; } = 5;
    /// <summary>Upper bound on pooled service database connections.</summary>
    public int MaximumPoolSize { get; set; } = 10;
    /// <summary>Duration of one job execution lease, in seconds.</summary>
    public int LeaseDurationSeconds { get; set; } = 60;
    /// <summary>Upper bound on a database outbox read batch.</summary>
    public int MaximumOutboxBatch { get; set; } = 100;
    /// <summary>Required only with the explicit plaintext exception for isolated synthetic test databases.
    /// General execution rejects that exception independently of this declaration.</summary>
    public bool IsolatedSynthetic { get; set; }
    /// <summary>Explicit plaintext exception for isolated synthetic database verification; General execution rejects it.</summary>
    public bool AllowUnencryptedIsolatedDatabase { get; set; }

    /// <summary>Checks connection presence, finite database limits and the explicit isolated plaintext exception.</summary>
    /// <returns>True when connection presence and finite database limits are valid.</returns>
    public bool HasValidLimits() => !string.IsNullOrWhiteSpace(ConnectionString) &&
        (!AllowUnencryptedIsolatedDatabase || IsolatedSynthetic) &&
        CommandTimeoutSeconds is >= 1 and <= 300 &&
        ConnectionTimeoutSeconds is >= 1 and <= 60 && MaximumPoolSize is >= 1 and <= 100 &&
        LeaseDurationSeconds is >= 1 and <= 3600 && MaximumOutboxBatch is >= 1 and <= 1000;
}
