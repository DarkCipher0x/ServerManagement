using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

// The namespace stays DcxManager.Infra (where the providers first used it, ADR-007); the code moved to Core in 0.5.1 so
// the integrations below the providers (BeyondTrust) pin the same way.
namespace DcxManager.Infra;

public enum TlsDecision { Accept, NeedsTrust, Mismatch }

/// <summary>
/// Trust-on-first-use pinning shared by the providers and integrations (ADR-007). A certificate that chains to a trusted
/// root is accepted while nothing is pinned; a self-signed one needs the user to compare the SHA-256 and trust it; once
/// pinned, any other certificate is refused (possible interception), whatever its chain says.
/// </summary>
public static class TlsPin
{
    public static TlsDecision Check(string pinned, string seen, SslPolicyErrors errors) =>
        pinned.Length > 0 ? (string.Equals(pinned, seen, StringComparison.OrdinalIgnoreCase) ? TlsDecision.Accept : TlsDecision.Mismatch)
        : errors == SslPolicyErrors.None ? TlsDecision.Accept : TlsDecision.NeedsTrust;

    public static string Sha256(X509Certificate cert) => Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));

    public static string Pretty(string hex) => string.Join(":", Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));

    /// <summary>The validation callback that applies the pin and reports what it saw (for handlers that need other options).</summary>
    public static RemoteCertificateValidationCallback Callback(Func<string> pinned, Action<string, TlsDecision> seen) => (_, cert, _, errors) =>
    {
        if (cert == null) return false;
        var sha = Sha256(cert);
        var d = Check(pinned(), sha, errors);
        seen(sha, d);
        return d == TlsDecision.Accept;
    };

    /// <summary>A handler that applies the pin and reports what it saw, on the offline-mode guarded stack (ADR-016).</summary>
    public static HttpMessageHandler Handler(Func<string> pinned, Action<string, TlsDecision> seen) => DcxManager.Services.Offline.Handler(new SocketsHttpHandler
    {
        UseCookies = false,
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = Callback(pinned, seen) },
    });

    // ---- a private CA, trusted for one connection only (ADR-125, 0.6.55) ------------------------------------------------
    // Never "ignore certificate errors": the server's certificate must chain to this one CA (no Windows root counts), carry
    // the server-authentication purpose and match the host name. A pin, when set, still decides first.

    /// <summary>The validation callback with an optional private CA (PEM, "" = Windows' trust as before).</summary>
    public static RemoteCertificateValidationCallback Callback(Func<string> pinned, Func<string> caPem, Action<string, TlsDecision> seen) => (_, cert, chain, errors) =>
    {
        if (cert == null) return false;
        var sha = Sha256(cert);
        var pin = pinned();
        var ca = pin.Length > 0 ? "" : caPem();
        var d = ca.Length > 0 ? (ChainsToCa(cert, chain, errors, ca) ? TlsDecision.Accept : TlsDecision.NeedsTrust) : Check(pin, sha, errors);
        seen(sha, d);
        return d == TlsDecision.Accept;
    };

    /// <summary>A handler with the pin and the optional private CA, on the offline-mode guarded stack (redirects off).</summary>
    public static HttpMessageHandler Handler(Func<string> pinned, Func<string> caPem, Action<string, TlsDecision> seen) => DcxManager.Services.Offline.Handler(new SocketsHttpHandler
    {
        UseCookies = false,
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = Callback(pinned, caPem, seen) },
    });

    /// <summary>True when <paramref name="cert"/> chains to the CA in <paramref name="caPem"/> alone, is valid for server
    /// authentication now, and nothing but the chain was wrong (a host-name mismatch is never forgiven).</summary>
    public static bool ChainsToCa(X509Certificate cert, X509Chain? presented, SslPolicyErrors errors, string caPem)
    {
        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None) return false;
        X509Certificate2 ca;
        try { ca = X509Certificate2.CreateFromPem(caPem); }
        catch (CryptographicException) { return false; }
        using (ca)
        using (var leaf = new X509Certificate2(cert))
        using (var chain = new X509Chain())
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            // Private CAs seldom publish revocation lists this PC can reach; offline mode would block them anyway.
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));   // server authentication
            // The intermediates the server sent (never trusted by themselves: only the CA above is an anchor).
            if (presented != null)
                foreach (var e in presented.ChainElements.Skip(1)) chain.ChainPolicy.ExtraStore.Add(e.Certificate);
            return chain.Build(leaf);
        }
    }

    /// <summary>A CA pinned only by its SHA-256 (syslog, log sinks): the server's chain must carry that CA, and the leaf
    /// must then chain to it with every signature, validity date and the server-auth EKU checked (<see cref="ChainsToCa"/>).
    /// Finding the CA's hash among the chain elements is not enough on its own: Windows still lists the CA above a leaf
    /// whose signature doesn't verify, so anyone could pair a forged leaf with the (public) CA certificate.</summary>
    public static bool ChainsToPinnedCa(X509Certificate cert, X509Chain? presented, SslPolicyErrors errors, string pinHex)
    {
        if (presented == null || pinHex.Length == 0) return false;
        var ca = presented.ChainElements.Skip(1).Select(e => e.Certificate).FirstOrDefault(c => Sha256(c).Equals(pinHex, StringComparison.OrdinalIgnoreCase));
        if (ca == null) return false;
        if (ca.SubjectName.RawData.AsSpan().SequenceEqual(ca.IssuerName.RawData)) return ChainsToCa(cert, presented, errors, ca.ExportCertificatePem());
        // A pinned issuing (intermediate) CA: Windows takes only self-signed anchors, so the chain is built normally with an
        // unknown root allowed, and the pinned CA must then be on the path it built (every signature up to it checked).
        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None) return false;
        using var leaf = new X509Certificate2(cert);
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));   // server authentication
        foreach (var e in presented.ChainElements.Skip(1)) chain.ChainPolicy.ExtraStore.Add(e.Certificate);
        if (!chain.Build(leaf)) return false;
        return chain.ChainElements.Skip(1).Any(e => Sha256(e.Certificate).Equals(pinHex, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What a CA file holds, checked before it is trusted.</summary>
    public sealed record CaInfo(string Pem, string Subject, string Sha256, DateTime NotBefore, DateTime NotAfter);

    /// <summary>Reads a CA certificate (PEM or DER). Refuses anything that isn't a self-signed CA certificate valid today; a
    /// private key in the file is never kept (only the certificate is re-exported).</summary>
    public static CaInfo ReadCa(byte[] file)
    {
        if (file.Length is 0 or > 64 * 1024) throw new ArgumentException("That isn't a certificate file (empty or larger than 64 KB).");
        X509Certificate2 c;
        try
        {
            var text = System.Text.Encoding.ASCII.GetString(file);
            c = text.Contains("-----BEGIN CERTIFICATE-----") ? X509Certificate2.CreateFromPem(text) : X509CertificateLoader.LoadCertificate(file);
        }
        catch (CryptographicException) { throw new ArgumentException("That file isn't an X.509 certificate (PEM or DER)."); }
        using (c)
        {
            var bc = c.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
            if (bc is not { CertificateAuthority: true }) throw new ArgumentException("That certificate isn't a CA (its basic constraints don't allow it to issue certificates).");
            if (!c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData)) throw new ArgumentException($"“{c.Subject}” is issued by “{c.Issuer}”: choose the root CA certificate at the top of the chain.");
            var now = DateTime.Now;
            if (now < c.NotBefore || now > c.NotAfter) throw new ArgumentException($"That CA certificate isn't valid today ({c.NotBefore:yyyy-MM-dd} to {c.NotAfter:yyyy-MM-dd}).");
            return new CaInfo(c.ExportCertificatePem(), c.Subject, Sha256(c), c.NotBefore, c.NotAfter);
        }
    }

    /// <summary>"subject · SHA-256 …" for a stored CA (or why it can't be read).</summary>
    public static string DescribeCa(string pem)
    {
        try { using var c = X509Certificate2.CreateFromPem(pem); return $"{c.Subject} · valid to {c.NotAfter:yyyy-MM-dd} · SHA-256 {Pretty(Sha256(c))}"; }
        catch (CryptographicException) { return "(the stored CA certificate can't be read)"; }
    }

    public static string UntrustedMessage(TlsDecision d, string sha) => d == TlsDecision.Mismatch
        ? $"⚠ CERTIFICATE CHANGED: the server now presents SHA-256 {Pretty(sha)}, not the one you trusted. This can mean interception. Check it on the server before trusting the new one."
        : $"certificate not trusted yet. SHA-256 {Pretty(sha)} — compare it with the certificate on the server, then click “Trust certificate”.";
}
