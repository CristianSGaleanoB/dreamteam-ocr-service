using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using OcrService.Application.Configuration;
using OcrService.Application.Messaging;
using StackExchange.Redis;

namespace OcrService.Infrastructure.Messaging;

/// <summary>Owns lazy authenticated TLS broker connectivity and the custom trust-anchor lifetime.</summary>
public sealed class ValkeyConnection : IAsyncDisposable
{
    /// <summary>Synchronizes connection-task creation and disposal state.</summary>
    private readonly object gate = new();
    /// <summary>Bounded role-authenticated TLS connection options; secret values remain private.</summary>
    private readonly ConfigurationOptions configuration;
    /// <summary>Shared in-flight or connected multiplexer task; failed creation can be retried on a later call.</summary>
    private Task<ConnectionMultiplexer>? connection;
    /// <summary>Whether connection acquisition is permanently closed.</summary>
    private bool disposed;
    /// <summary>Owned custom root certificate used for broker TLS validation.</summary>
    private readonly X509Certificate2 authority;
    /// <summary>Validates broker settings and loads private credentials/trust material without immediately connecting.</summary>
    /// <param name="options">Configured request/outcome streams, consumer group and finite broker limits.</param>
    public ValkeyConnection(BrokerOptions options)
    {
        if (!options.IsValid()) throw new ArgumentException("Invalid isolated OCR broker configuration.");
        authority = X509CertificateLoader.LoadCertificateFromFile(options.CertificateAuthorityFile);
        configuration = new ConfigurationOptions
        {
            User = options.Username, Password = File.ReadAllText(options.PasswordFile).Trim(),
            AbortOnConnectFail = true, ConnectRetry = 0, ConnectTimeout = options.OperationTimeoutMilliseconds,
            AsyncTimeout = options.OperationTimeoutMilliseconds, SyncTimeout = options.OperationTimeoutMilliseconds,
            Ssl = true, SslHost = options.ServerName, BacklogPolicy = BacklogPolicy.FailFast,
            SslClientAuthenticationOptions = host => ClientTls(host, authority)
        };
        configuration.EndPoints.Add(options.Endpoint);

    }
    /// <summary>Builds TLS 1.2/1.3 name/serverAuth validation with the configured custom root; revocation checking is disabled.</summary>
    /// <param name="host">Expected TLS server name.</param>
    /// <param name="authority">Owned custom root certificate used for TLS validation.</param>
    /// <returns>Name/serverAuth-constrained TLS options using the configured custom root and disabled revocation checking.</returns>
    public static SslClientAuthenticationOptions ClientTls(string host, X509Certificate2 authority)
    {
        var chain = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck, VerificationFlags = X509VerificationFlags.NoFlag };
        chain.CustomTrustStore.Add(authority);
        chain.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        return new() { TargetHost = host, CertificateChainPolicy = chain,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 };
    }
    /// <summary>Reuses the shared connection task or recreates a failed one, allowing caller cancellation of the wait.</summary>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the shared authenticated TLS broker connection; the adapter retains its lifetime.</returns>
    public async Task<IConnectionMultiplexer> GetAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<ConnectionMultiplexer> pending;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (connection is null || connection.IsFaulted || connection.IsCanceled)
                connection = ConnectionMultiplexer.ConnectAsync(configuration);
            pending = connection;
        }
        try { return await pending.WaitAsync(cancellationToken); }
        catch (RedisException) { throw new OcrTransportException(TransportFailureKind.Unavailable); }
    }
    /// <summary>Closes owned connectivity and disposes its custom root even when broker disposal fails.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            Task<ConnectionMultiplexer>? pending;
            lock (gate) { disposed = true; pending = connection; }
            if (pending is not null)
            {
                try { await (await pending).DisposeAsync(); }
                catch (RedisException) { }
            }
        }
        finally { authority.Dispose(); }
    }
}
