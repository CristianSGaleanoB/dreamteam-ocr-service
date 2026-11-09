using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using OcrService.Application.Configuration;
using OcrService.Application.Messaging;
using StackExchange.Redis;

namespace OcrService.Infrastructure.Messaging;

public sealed class ValkeyConnection : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly ConfigurationOptions configuration;
    private Task<ConnectionMultiplexer>? connection;
    private bool disposed;
    private readonly X509Certificate2 authority;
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
    public static SslClientAuthenticationOptions ClientTls(string host, X509Certificate2 authority)
    {
        var chain = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck, VerificationFlags = X509VerificationFlags.NoFlag };
        chain.CustomTrustStore.Add(authority);
        chain.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        return new() { TargetHost = host, CertificateChainPolicy = chain,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 };
    }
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
