namespace OcrService.Application.Configuration;

public sealed class DatabaseOptions
{
    public string ConnectionString { get; set; } = "";
    public string RuntimeRole { get; set; } = "";
    public int CommandTimeoutSeconds { get; set; } = 30;
    public int ConnectionTimeoutSeconds { get; set; } = 5;
    public int MaximumPoolSize { get; set; } = 10;
    public int LeaseDurationSeconds { get; set; } = 60;
    public int MaximumOutboxBatch { get; set; } = 100;
    /// <summary>Required only with the explicit plaintext exception for isolated synthetic test databases.
    /// General execution rejects that exception independently of this declaration.</summary>
    public bool IsolatedSynthetic { get; set; }
    public bool AllowUnencryptedIsolatedDatabase { get; set; }

    public bool HasValidLimits() => !string.IsNullOrWhiteSpace(ConnectionString) &&
        (!AllowUnencryptedIsolatedDatabase || IsolatedSynthetic) &&
        CommandTimeoutSeconds is >= 1 and <= 300 &&
        ConnectionTimeoutSeconds is >= 1 and <= 60 && MaximumPoolSize is >= 1 and <= 100 &&
        LeaseDurationSeconds is >= 1 and <= 3600 && MaximumOutboxBatch is >= 1 and <= 1000;
}
