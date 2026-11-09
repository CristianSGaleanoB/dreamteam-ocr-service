namespace OcrService.Application.Configuration;

/// <summary>Processing admission only; authoritative G5 events never authorize Django writes.</summary>
public sealed class G5AdmissionOptions
{
    public bool Enabled { get; set; }
    public bool AuthoritativeEnabled { get; set; }
    public bool IntakeEnabled { get; set; }
    public bool IsValid() => (!AuthoritativeEnabled || Enabled) && (!IntakeEnabled || (Enabled && AuthoritativeEnabled));
}
