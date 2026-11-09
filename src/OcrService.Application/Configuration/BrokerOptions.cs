namespace OcrService.Application.Configuration;

public sealed class BrokerOptions
{
    public bool Enabled { get; set; }
    public bool IsolatedSynthetic { get; set; }
    public bool IsolatedGeneral { get; set; }
    public string Endpoint { get; set; } = "";
    public string Username { get; set; } = "";
    public string PasswordFile { get; set; } = "";
    public string CertificateAuthorityFile { get; set; } = "";
    public string ServerName { get; set; } = "";
    public string RequestStream { get; set; } = "";
    public string OutcomeStream { get; set; } = "";
    public string DeadLetterStream { get; set; } = "";
    public string RequestGroup { get; set; } = "";
    public string ConsumerName { get; set; } = "";
    public int OperationTimeoutMilliseconds { get; set; } = 5000;
    public int BatchSize { get; set; } = 8;
    public long ReclaimAfterMilliseconds { get; set; } = 60000;

    public bool IsValid() => (IsolatedSynthetic ^ IsolatedGeneral) && !string.IsNullOrWhiteSpace(Endpoint) &&
        !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(ServerName) &&
        !string.IsNullOrWhiteSpace(PasswordFile) && !string.IsNullOrWhiteSpace(CertificateAuthorityFile) &&
        new[] { RequestStream, OutcomeStream, DeadLetterStream }.All(s =>
            !string.IsNullOrWhiteSpace(s) && s.Length <= 128) &&
        new[] { RequestStream, OutcomeStream, DeadLetterStream }.Distinct(StringComparer.Ordinal).Count() == 3 &&
        !string.IsNullOrWhiteSpace(RequestGroup) && RequestGroup.Length <= 128 &&
        !string.IsNullOrWhiteSpace(ConsumerName) && ConsumerName.Length <= 128 &&
        OperationTimeoutMilliseconds is >= 100 and <= 60000 && BatchSize is >= 1 and <= 64 &&
        ReclaimAfterMilliseconds is >= 1 and <= 3600000;
}
