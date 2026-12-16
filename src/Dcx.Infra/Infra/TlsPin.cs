namespace DcxManager.Infra;

/// <summary>A provider that pins a server certificate on first use (Proxmox, Unraid). The Infrastructure screen offers
/// "Trust certificate…" when <see cref="LastTls"/> isn't Accept. The pinning itself (<see cref="TlsPin"/>) is in Core
/// since 0.5.1, shared with the integrations.</summary>
public interface ITlsPinned
{
    string LastSeenSha256 { get; }
    TlsDecision LastTls { get; }
}

/// <summary>A provider whose connection can trust a private root CA instead of Windows' roots (0.6.55, ADR-125: Automation
/// Platform). The Infrastructure screen offers "Trust a private CA…" for it; the CA lives in
/// <see cref="ProviderConfig.TlsCaPem"/>.</summary>
public interface IPrivateCaTrust : ITlsPinned
{
}
