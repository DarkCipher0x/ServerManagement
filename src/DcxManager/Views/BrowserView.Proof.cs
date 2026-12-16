using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DcxManager.Browser;
using DcxManager.Infra;

namespace DcxManager.Views;

/// <summary>
/// ADR-133 (0.6.55): the address chip and Fill sign-in claim security only on POSITIVE PROOF about the page committed in
/// the main frame, never inferred from a missing certificate-error event. The proof comes from the DevTools Protocol:
/// <c>Network.responseReceived</c> (the main frame's Document response: loaderId, URL, security state, certificate
/// subject), <c>Page.frameNavigated</c> (the page actually committed in the main frame, by loaderId), then
/// <c>Security.visibleSecurityStateChanged</c> (the visible page's state and its certificate chain, leaf first). The
/// last carries no URL or loaderId, so it is bound to the record opened by the main frame's commit and accepted only
/// while that page is still the current one, and only if its certificate subject equals the bound response's. Anything
/// missing, out of order or inconsistent leaves the page Unverified: no lock, and fill refused (fail closed; the domain
/// is experimental).
/// </summary>
public sealed partial class BrowserView
{
    /// <summary>The longest address the proof accepts (longer ones are never verified).</summary>
    public const int MaxProofUrl = Portals.MaxUrl;

    /// <summary>What is known about the page committed in the main frame.</summary>
    public sealed class PageProof
    {
        public required string LoaderId { get; init; }
        public required Uri Url { get; init; }
        public required string HostPort { get; init; }
        public string? ResponseState { get; init; }
        public string? ResponseSubject { get; init; }
        /// <summary>The bound response's certificate details (issuer, validity in Unix seconds, SAN entries, sorted).</summary>
        public CertDetails? ResponseCert { get; init; }
        public bool ResponseBound { get; init; }
        public string? VisibleState { get; set; }
        public bool CertificateError { get; set; }
        public string? LeafSha256 { get; set; }
        public string? LeafSubject { get; set; }
        public bool SecurityBound { get; set; }
        public string? Unverified { get; set; }
        public bool Verified => ResponseBound && SecurityBound && Unverified == null && LeafSha256 != null;
    }

    /// <summary>The proof for the page in the main frame now (null while a navigation is pending or nothing committed).</summary>
    public PageProof? Proof { get; private set; }
    private string? _mainFrameId;
    private bool _cdpReady;
    private readonly Dictionary<string, (string FrameId, string Url, string? State, CertDetails? Cert)> _documentResponses = new(StringComparer.Ordinal);

    /// <summary>What the main-frame response reports about its certificate (Chromium's securityDetails).</summary>
    public sealed record CertDetails(string? Subject, string? Issuer, double? ValidFrom, double? ValidTo, string[] San);

    /// <summary>How long after a page is done its security report may take before the page stays Unverified (ADR-133).</summary>
    public static readonly TimeSpan SecurityReportTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Self-test hook: sees every DevTools event first; returns the JSON to use (changed or not), or null to drop it.</summary>
    internal static Func<string, string, string?>? CdpEventForTest { get; set; }

    /// <summary>Self-test hook: delivers a DevTools event as if the browser had sent it (a late or replayed event).</summary>
    internal void InjectCdpForTest(string eventName, string json) => OnCdp(eventName, json);

    private async Task StartProofAsync(Microsoft.Web.WebView2.Core.CoreWebView2 core)
    {
        try
        {
            foreach (var ev in new[] { "Network.responseReceived", "Page.frameNavigated", "Security.visibleSecurityStateChanged" })
            {
                var name = ev;
                // Only the page's own session (an attached worker or frame would report on a session of its own).
                core.GetDevToolsProtocolEventReceiver(name).DevToolsProtocolEventReceived += (_, a) => { if (string.IsNullOrEmpty(a.SessionId)) OnCdp(name, a.ParameterObjectAsJson); };
            }
            foreach (var m in new[] { "Page.enable", "Network.enable", "Security.enable" }) await core.CallDevToolsProtocolMethodAsync(m, "{}");
            _cdpReady = true;
        }
        catch (Exception ex) { _cdpReady = false; App.Log("Portal certificate proof (DevTools)", ex); }   // no proof: never a lock
    }

    private void OnCdp(string eventName, string json)
    {
        if (_disposed) return;
        if (SelfTest.Running && CdpEventForTest is { } hook) {   // read only while the self-test runs (2026-11-28 review)
            if (hook(eventName, json) is not { } changed) return; json = changed; }
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            switch (eventName)
            {
                case "Network.responseReceived":
                    if (Str(r, "type") != "Document") return;
                    var resp = r.GetProperty("response");
                    CertDetails? cert = null;
                    if (resp.TryGetProperty("securityDetails", out var sd) && sd.ValueKind == JsonValueKind.Object)
                        cert = new CertDetails(Str(sd, "subjectName"), Str(sd, "issuer"), Num(sd, "validFrom"), Num(sd, "validTo"),
                            sd.TryGetProperty("sanList", out var san) && san.ValueKind == JsonValueKind.Array ? san.EnumerateArray().Select(x => x.GetString() ?? "").OrderBy(x => x, StringComparer.Ordinal).ToArray() : Array.Empty<string>());
                    if (_documentResponses.Count > 32) _documentResponses.Clear();
                    _documentResponses[Str(r, "loaderId") ?? ""] = (Str(r, "frameId") ?? "", Str(resp, "url") ?? "", Str(resp, "securityState"), cert);
                    return;
                case "Page.frameNavigated":
                    var frame = r.GetProperty("frame");
                    if (frame.TryGetProperty("parentId", out _)) return;   // a sub-frame: not the page's own proof
                    _mainFrameId = Str(frame, "id");
                    Proof = OpenProof(Str(frame, "loaderId") ?? "", Str(frame, "url") ?? "", _mainFrameId ?? "");
                    break;
                case "Security.visibleSecurityStateChanged":
                    if (Proof is not { } p) return;   // nothing committed (pending): it can't belong to a page we know
                    ApplySecurityState(p, r.GetProperty("visibleSecurityState"));
                    break;
                default: return;
            }
            ShowAddress();
        }
        catch (Exception ex) { if (Proof != null) Proof.Unverified = "unreadable DevTools event"; App.Log("Portal certificate proof", ex); ShowAddress(); }
    }

    /// <summary>The record for the page just committed in the main frame: its URL parsed with System.Uri (exact host:port),
    /// and bound to the main frame's Document response with the same loaderId and the same URL.</summary>
    private PageProof? OpenProof(string loaderId, string url, string frameId)
    {
        if (url.Length > MaxProofUrl || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        var hp = Portals.HostPort(u);
        string? why = null;
        bool bound = false; string? state = null; CertDetails? cert = null;
        if (!_documentResponses.TryGetValue(loaderId, out var resp) && !(Mutated("proof-loader") && _documentResponses.Count > 0 && (resp = _documentResponses.Values.Last()).Url != null)) why = "no document response for this page";
        else if (resp.FrameId != frameId) why = "the response belongs to another frame";
        else if (!Uri.TryCreate(resp.Url, UriKind.Absolute, out var ru) || Portals.HostPort(ru) != hp || !string.Equals(ru.Scheme, u.Scheme, StringComparison.OrdinalIgnoreCase)
                 || ru.GetLeftPart(UriPartial.Query) != u.GetLeftPart(UriPartial.Query)) why = "the response is for another address";
        else { bound = true; state = resp.State; cert = resp.Cert; }
        _documentResponses.Remove(loaderId);
        return new PageProof { LoaderId = loaderId, Url = u, HostPort = hp, ResponseBound = bound, ResponseState = state, ResponseSubject = cert?.Subject, ResponseCert = cert, Unverified = why };
    }

    /// <summary>The visible page's security state, applied to the committed page's record: the first one binds the
    /// certificate (its subject must equal the response's); later ones (sub-resources) can only lower the state.</summary>
    private static void ApplySecurityState(PageProof p, JsonElement vs)
    {
        var state = Str(vs, "securityState");
        bool error = false; string? leaf = null, leafSubject = null; byte[]? leafDer = null;
        if (vs.TryGetProperty("certificateSecurityState", out var cs))
        {
            error = cs.TryGetProperty("certificateNetworkError", out var ne) && ne.ValueKind == JsonValueKind.String && ne.GetString()!.Length > 0;
            leafSubject = Str(cs, "subjectName");
            if (cs.TryGetProperty("certificate", out var chain) && chain.ValueKind == JsonValueKind.Array && chain.GetArrayLength() > 0 && chain[0].GetString() is { } der)
            {
                leafDer = Convert.FromBase64String(der);
                leaf = Convert.ToHexString(SHA256.HashData(leafDer));
            }
        }
        if (!p.SecurityBound)
        {
            p.SecurityBound = true;
            p.VisibleState = state; p.CertificateError = error; p.LeafSha256 = leaf; p.LeafSubject = leafSubject;
            if (p.Url.Scheme == Uri.UriSchemeHttps && (leaf == null || (!Mutated("proof-x509") && LeafMismatch(leafDer, p.ResponseCert) is { } why)))
                p.Unverified ??= "the certificate shown doesn't match the page's response" + (leaf == null ? " (no certificate)" : " (" + LeafMismatch(leafDer, p.ResponseCert) + ")");
            return;
        }
        // Later events for the same page: a different certificate, or a newly reported error, only lowers it.
        if (leaf != null && !string.Equals(leaf, p.LeafSha256, StringComparison.OrdinalIgnoreCase)) p.Unverified ??= "the page's certificate changed";
        if (error) p.CertificateError = true;
        if (state != "secure") p.VisibleState = state;
    }

    /// <summary>What the proof says about <paramref name="hp"/> (the address shown): Pinned, Secure, Untrusted or
    /// Changed (the certificate is offered for trust), or null when nothing is proven for it.</summary>
    private WebSecurity? Proven(string hp)
    {
        if (!_cdpReady || Proof is not { } p || p.HostPort != hp || p.Url.Scheme != Uri.UriSchemeHttps || !p.Verified) return null;
        var pin = Portals.Pin(hp);
        if (pin != null) return string.Equals(pin.Sha256, p.LeafSha256, StringComparison.OrdinalIgnoreCase) ? WebSecurity.Pinned : WebSecurity.Changed;
        if (p.VisibleState == "secure" && !p.CertificateError && p.ResponseState == "secure") return WebSecurity.Secure;
        return p.CertificateError ? WebSecurity.Untrusted : null;
    }

    /// <summary>Why the leaf certificate (DER, parsed) doesn't match the bound response's details, or null when subject,
    /// issuer, validity and the SAN list all agree (ADR-133: a late or stray event has to match on all of them).</summary>
    private static string? LeafMismatch(byte[]? der, CertDetails? resp)
    {
        if (der == null || resp == null) return "no details";
        try
        {
            using var c = X509CertificateLoader.LoadCertificate(der);
            if (!string.Equals(c.GetNameInfo(X509NameType.SimpleName, false), resp.Subject, StringComparison.Ordinal)) return "subject";
            if (!string.Equals(c.GetNameInfo(X509NameType.SimpleName, true), resp.Issuer, StringComparison.Ordinal)) return "issuer";
            if (resp.ValidFrom is not { } vf || Math.Abs(new DateTimeOffset(c.NotBefore.ToUniversalTime()).ToUnixTimeSeconds() - vf) > 1) return "valid from";
            if (resp.ValidTo is not { } vt || Math.Abs(new DateTimeOffset(c.NotAfter.ToUniversalTime()).ToUnixTimeSeconds() - vt) > 1) return "valid to";
            var san = new List<string>();
            foreach (var ext in c.Extensions)
                if (ext is X509SubjectAlternativeNameExtension sa) { san.AddRange(sa.EnumerateDnsNames()); san.AddRange(sa.EnumerateIPAddresses().Select(ip => ip.ToString())); }
            if (!san.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(resp.San, StringComparer.Ordinal)) return "SAN list";
            return null;
        }
        catch (CryptographicException) { return "unreadable certificate"; }
    }

    private static double? Num(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
