using OcrService.Application.Configuration;

namespace OcrService.Application.Tests;

public sealed class GeneralRuntimePolicyTests
{
    private static BrokerOptions Broker() => new()
    {
        IsolatedGeneral = true, Endpoint = "broker:6380", Username = "worker",
        PasswordFile = "/private/worker", CertificateAuthorityFile = "/private/ca.crt", ServerName = "broker",
        RequestStream = "requests", OutcomeStream = "outcomes", DeadLetterStream = "quarantine",
        RequestGroup = "workers", ConsumerName = "worker-one"
    };

    [Fact]
    public void GeneralBrokerPolicyIsTruthfulAndRetainsBoundedRoleAndTlsInputs()
    {
        var options = Broker();
        Assert.True(options.IsValid());
        options.IsolatedSynthetic = true;
        Assert.False(options.IsValid());
        options.IsolatedSynthetic = false;
        options.CertificateAuthorityFile = "";
        Assert.False(options.IsValid());
        options = Broker();
        options.BatchSize = 0;
        Assert.False(options.IsValid());
    }

    [Fact]
    public void GeneralDatabasePolicyCannotUseTheHistoricalPlaintextException()
    {
        var options = new DatabaseOptions { IsolatedGeneral = true, ConnectionString = "synthetic placeholder" };
        Assert.True(options.HasValidLimits());
        options.AllowUnencryptedIsolatedDatabase = true;
        Assert.False(options.HasValidLimits());
        options.AllowUnencryptedIsolatedDatabase = false;
        options.IsolatedSynthetic = true;
        Assert.False(options.HasValidLimits());
        options.IsolatedGeneral = false;
        options.AllowUnencryptedIsolatedDatabase = true;
        Assert.True(options.HasValidLimits());
    }
}
