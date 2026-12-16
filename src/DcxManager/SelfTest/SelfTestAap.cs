using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using DcxManager.Infra;
using DcxManager.Infra.Aap;
using DcxManager.Services;
using DcxManager.Views;

namespace DcxManager;

/// <summary>
/// 0.6.55 (ADR-125): Red Hat Ansible Automation Platform / AWX against a fake controller API (an HTTP handler; nothing on the
/// network). https only; the API found at /api/controller/v2/ (AAP 2.5+ gateway) or /api/v2/ (2.4, AWX); the token only in a
/// Bearer header, never in a URL; a superuser token warned about and a wrong one reported; paging followed only under the API
/// root on the same server; organizations, inventories, hosts, projects, templates, workflows and jobs listed; a launch with a
/// limit followed to the end, check mode and extra vars refused when the template doesn't prompt for them; a survey template
/// refused on the Infrastructure screen and launched from the Ansible screen with its answers and launch-time password in the
/// POST body only (never in the audit log or output); Stop cancels the job in AAP; a project sync followed; the private CA:
/// only a self-signed CA certificate is accepted, a key in the file is never kept, a server certificate must chain to it, be for
/// server authentication and match the host name, and a pin still decides first.
/// </summary>
public static class AapTests
{
    private const string Token = "aap-tok-7Qx-selftest";   // secret-scan: example

    public static async Task RunAsync(Action<string> ok, Action<string, Exception?> fail)
    {
        var cred = new Credential { Name = "selftest-aap", Kind = CredentialKind.Password, Username = "", Secret = Token };
        AppData.Current.Credentials.Add(cred);
        var audit = new List<AuditEntry>();
        void OnAudit(AuditEntry e) { lock (audit) audit.Add(e); }
        AuditLog.Added += OnAudit;
        try
        {
            await ClientAndProviderAsync(cred, audit, ok, fail);
            await ScreenAsync(cred, audit, ok, fail);
            PrivateCa(ok, fail);
        }
        finally
        {
            AuditLog.Added -= OnAudit;
            AppData.Current.Credentials.Remove(cred);
            AppData.Current.InfraProviders.RemoveAll(c => c.Name.StartsWith("selftest-aap"));
            AppData.Save();
        }
    }

    private static async Task ClientAndProviderAsync(Credential cred, List<AuditEntry> audit, Action<string> ok, Action<string, Exception?> fail)
    {
        try
        {
            if (AapClient.ValidateEndpoint("http://aap.example.test") == null || AapClient.ValidateEndpoint("https://aap.example.test/api/v2") == null
                || AapClient.ValidateEndpoint("https://u@aap.example.test") == null || AapClient.ValidateEndpoint("https://aap.example.test") != null) throw new Exception("endpoint checks");
            if (ProviderKinds.Find("aap") is not { PinsTls: true, NeedsUser: false }) throw new Exception("aap isn't a registered kind");

            foreach (var gateway in new[] { true, false })
            {
                var fake = new FakeAap(gateway);
                var c = new ProviderConfig { Kind = "aap", Name = "selftest-aap", Endpoint = "https://aap.example.test", CredentialId = cred.Id, AllowChanges = true };
                var p = new AapProvider(c, fake) { PollEvery = TimeSpan.FromMilliseconds(10), VerifyFor = TimeSpan.FromSeconds(5) };
                var caps = await p.DetectAsync(CancellationToken.None);
                var want = gateway ? "2.5+" : "controller / AWX";
                if (!caps.Reachable || !caps.Detail.Contains(want) || !caps.Detail.Contains("svc-dcx") || caps.Notes.Any(n => n.Contains("superuser"))) throw new Exception($"detect ({(gateway ? "gateway" : "AWX")}): {caps.Detail} | {string.Join(" | ", caps.Notes)}");
                var api = await p.ClientAsync(CancellationToken.None);
                if (api.Root != (gateway ? "/api/controller/v2/" : "/api/v2/")) throw new Exception("root: " + api.Root);
                var inv = await p.InventoryAsync(CancellationToken.None);
                foreach (var k in new[] { "organization", "inventory", "host", "project", "job template", "workflow", "job" })
                    if (!inv.Any(o => o.Kind == k)) throw new Exception("inventory has no " + k + ": " + string.Join(",", inv.Select(o => o.Kind).Distinct()));
                if (inv.Count(o => o.Kind == "host") != 3) throw new Exception("paging: hosts " + inv.Count(o => o.Kind == "host"));
                if (!gateway) continue;

                // Paging stays on this server and under the API root.
                if (api.NextPath("https://evil.example.test/api/controller/v2/hosts/?page=2") != null || api.NextPath("/api/gateway/v1/users/") != null
                    || api.NextPath("/api/controller/v2/../../x") != null || api.NextPath("/api/controller/v2/hosts/?page=2") != "api/controller/v2/hosts/?page=2") throw new Exception("next-link checks");
                if ((await api.ListAsync("evil/", 100, CancellationToken.None)).Count != 1) throw new Exception("a cross-server next link was followed");

                // Launch with a limit: followed to its end and verified; the limit in the body; audited without values it shouldn't hold.
                var deploy = inv.Single(o => o.Kind == "job template" && o.Name == "Deploy web");
                var r = await p.RunAsync(AapProvider.Launch, deploy, new Dictionary<string, string> { ["limit"] = "web*", ["mode"] = "run" }, CancellationToken.None);
                if (!r.Verified || r.Output?.Contains("PLAY RECAP") != true || fake.Posts.Last().Body?["limit"]?.ToString() != "web*") throw new Exception("launch: " + r.Message);
                var check = await p.RunAsync(AapProvider.Launch, deploy, new Dictionary<string, string> { ["mode"] = "check" }, CancellationToken.None);
                if (check.Accepted || !check.Message.Contains("check mode")) throw new Exception("check mode accepted for a template that doesn't prompt for the job type: " + check.Message);
                var survey = inv.Single(o => o.Kind == "job template" && o.Name == "Patch with survey");
                if (p.Forbidden(AapProvider.Launch, survey, caps) == null) throw new Exception("a survey template offered on the Infrastructure screen");
                var wf = await p.RunAsync(AapProvider.Launch, inv.Single(o => o.Kind == "workflow"), new Dictionary<string, string> { ["mode"] = "run" }, CancellationToken.None);
                if (!wf.Verified || wf.Output?.Contains("Deploy web: successful") != true) throw new Exception("workflow: " + wf.Message);
                var sync = await p.RunAsync(AapProvider.Sync, inv.Single(o => o.Kind == "project"), CancellationToken.None);
                if (!sync.Verified || !fake.Synced) throw new Exception("project sync: " + sync.Message);
                var running = inv.Single(o => o.Kind == "job" && o.Status == "running");
                var cancel = await p.RunAsync(AapProvider.Cancel, running, CancellationToken.None);
                if (!cancel.Verified || !fake.Canceled.Contains(602)) throw new Exception("cancel: " + cancel.Message);
                var bad = await p.RunAsync(AapProvider.Launch, deploy with { Id = "jt:10/../../x" }, new Dictionary<string, string> { ["mode"] = "run" }, CancellationToken.None);
                if (bad.Accepted) throw new Exception("an unexpected id was accepted");

                // A redirect is refused, never followed with the token.
                fake.RedirectPing = true;
                try { await api.GetAsync("ping/", CancellationToken.None); throw new Exception("a redirect was accepted"); } catch (InvalidOperationException) { }
                fake.RedirectPing = false;

                // The token: only ever in the Bearer header.
                if (fake.Urls.Any(u => u.Contains(Token))) throw new Exception("the token in a URL");
                if (fake.WithoutBearer > 0) throw new Exception("requests without the Bearer header: " + fake.WithoutBearer);
                lock (audit) if (audit.Any(a => (a.Result + a.Action).Contains(Token))) throw new Exception("the token in the audit log");

                fake.Super = true;
                var c2 = await new AapProvider(c, fake).DetectAsync(CancellationToken.None);
                if (!c2.Notes.Any(n => n.Contains("superuser"))) throw new Exception("no warning for a superuser token");
                cred.Secret = "wrong";
                var c3 = await new AapProvider(c, fake).DetectAsync(CancellationToken.None);
                cred.Secret = Token;
                if (c3.Reachable || !c3.Detail.Contains("401")) throw new Exception("a wrong token: " + c3.Detail);
            }
            ok("Automation Platform API: https only, address without path; the API found at /api/controller/v2/ (AAP 2.5+ gateway) and /api/v2/ (2.4 / AWX); the token only in the Bearer header (never a URL or the audit log); organizations, inventories, hosts (paged), projects, job templates, workflows and recent jobs listed; next links followed only under the API root on this server; a redirect refused; a launch with a limit followed to its end; check mode refused when the template doesn't prompt for it; a survey template not offered here; a workflow's nodes reported; a project sync followed; a running job canceled; an odd id refused; a superuser token warned about; a wrong token reported");
        }
        catch (Exception ex) { fail("Automation Platform API", ex); }

        try
        {
            var info = new AapClient.LaunchInfo(AskLimit: false, AskVariables: false, AskJobType: false, CanStartAlone: false, PasswordsNeeded: [], VariablesNeeded: [],
                Survey: [new("version", "Version", "text", true, "1.0", []), new("count", "Count", "integer", false, "", []), new("tier", "Tier", "multiplechoice", true, "", ["web", "db"])]);
            var body = AapClient.LaunchBody(info, new AapClient.Launch(Answers: new Dictionary<string, string> { ["count"] = "3", ["tier"] = "db" }), false);
            if (body["extra_vars"]?["version"]?.ToString() != "1.0" || body["extra_vars"]?["count"]?.GetValue<long>() != 3 || body["extra_vars"]?["tier"]?.ToString() != "db" || body.ContainsKey("limit")) throw new Exception("survey body: " + body.ToJsonString());
            foreach (var bad in new Func<JsonObject>[]
            {
                () => AapClient.LaunchBody(info, new AapClient.Launch(Limit: "web*", Answers: new Dictionary<string, string> { ["tier"] = "db" }), false),          // limit not prompted
                () => AapClient.LaunchBody(info, new AapClient.Launch(ExtraVars: "{\"a\":1}", Answers: new Dictionary<string, string> { ["tier"] = "db" }), false), // vars not prompted
                () => AapClient.LaunchBody(info, new AapClient.Launch(Answers: new Dictionary<string, string> { ["tier"] = "cache" }), false),                    // not a choice
                () => AapClient.LaunchBody(info, new AapClient.Launch(Answers: new Dictionary<string, string> { ["tier"] = "db", ["count"] = "x" }), false),     // not a number
                () => AapClient.LaunchBody(info with { Survey = [] , AskVariables = true }, new AapClient.Launch(ExtraVars: "{\"a b\":1}"), false),             // not a name
                () => AapClient.LaunchBody(info with { Survey = [], AskVariables = true }, new AapClient.Launch(ExtraVars: "a: 1"), false),                    // not JSON
                () => AapClient.LaunchBody(info with { Survey = [], PasswordsNeeded = ["ssh_password"] }, new AapClient.Launch(), false),                      // password missing
            })
            {
                try { bad(); throw new Exception("accepted: " + bad.Method.Name); } catch (ArgumentException) { }
            }
            ok("Automation Platform launch body: survey answers typed (text, integer, choice) with defaults filled; a limit, extra vars or check mode the template doesn't prompt for, an answer outside the choices, a non-number, a bad variable name, extra vars that aren't a JSON object and a missing launch-time password are all refused before anything is sent");
        }
        catch (Exception ex) { fail("Automation Platform launch body", ex); }
    }

    private static async Task ScreenAsync(Credential cred, List<AuditEntry> audit, Action<string> ok, Action<string, Exception?> fail)
    {
        var c = new ProviderConfig { Kind = "aap", Name = "selftest-aap-screen", Endpoint = "https://aap.example.test", CredentialId = cred.Id, AllowChanges = false, Environment = "PRODUCTION" };
        AppData.Current.InfraProviders.Add(c);
        var confirmWas = Dialogs.ConfirmForTests;
        try
        {
            var fake = new FakeAap(true);
            var view = new AnsibleView
            {
                AapProviderForTest = cfg => new AapProvider(cfg, fake) { PollEvery = TimeSpan.FromMilliseconds(10) },
                AapPollEvery = TimeSpan.FromMilliseconds(10),
                PromptForTest = what => what.StartsWith("Version") ? "2.4" : what.StartsWith("DB password") ? "Db-S3cret-pw" : what.Contains("ssh_password") ? "Ssh-S3cret-pw" : "",
            };
            await view.AapLoadForTest();
            view.AapSelectForTest(c.Id, "Patch with survey", "db*", false, "{\"region\": \"eu\"}");
            try { await view.AapLaunchForTest(); throw new Exception("a launch on a read-only connection went ahead"); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("read-only")) { }

            c.AllowChanges = true;
            Dialogs.ConfirmForTests = true;
            Dialogs.SelfTestConfirms.Clear();
            view.AapSelectForTest(c.Id, "Patch with survey", "db*", false, "{\"region\": \"eu\"}");
            await view.AapLaunchForTest();
            var confirm = Dialogs.SelfTestConfirms.LastOrDefault();
            if (confirm.TypeToConfirm != "Patch with survey" || confirm.Env != "PRODUCTION") throw new Exception("a PRODUCTION launch without the typed confirmation");
            var post = fake.Posts.Last(x => x.Path.EndsWith("/11/launch/")).Body!;
            if (post["extra_vars"]?["version"]?.ToString() != "2.4" || post["extra_vars"]?["db_pw"]?.ToString() != "Db-S3cret-pw" || post["extra_vars"]?["region"]?.ToString() != "eu"
                || post["ssh_password"]?.ToString() != "Ssh-S3cret-pw" || post["limit"]?.ToString() != "db*") throw new Exception("launch body: " + post.ToJsonString());
            if (!view.OutputForTest.Contains("ok: [db01]") || view.OutputForTest.Contains("\u001b[") || !view.StatusForTest.Contains("finished successfully")) throw new Exception("streamed output: " + view.StatusForTest + "\n" + view.OutputForTest);
            lock (audit)
            {
                if (!audit.Any(a => a.Action == "AAP launch Patch with survey" && a.Result.Contains("job 601") && a.Result.Contains("limit db*"))) throw new Exception("launch not audited");
                if (audit.Any(a => (a.Action + a.Result).Contains("S3cret") || (a.Action + a.Result).Contains("region"))) throw new Exception("a secret or extra vars in the audit log");
            }
            if (view.OutputForTest.Contains("S3cret")) throw new Exception("a password in the output");

            // Stop: the job is canceled in AAP.
            view.AapSelectForTest(c.Id, "Long job", "", false, "");
            var run = view.AapLaunchForTest();
            for (int i = 0; i < 200 && !view.AapRunningForTest; i++) await Task.Delay(10);
            view.StopForTest();
            try { await run; } catch (OperationCanceledException) { }
            if (!fake.Canceled.Contains(603) || !view.OutputForTest.Contains("cancel requested")) throw new Exception("Stop didn't cancel the job in AAP");
            view.Dispose();

            // The Infrastructure screen offers the private CA for this kind.
            var menu = new InfraView().ProviderMenu(c).OfType<System.Windows.Controls.MenuItem>().Select(m => m.Header?.ToString() ?? "").ToList();
            if (!menu.Contains("Trust a private CA…")) throw new Exception("no private-CA item: " + string.Join(" | ", menu));
            ok("Ansible screen → Automation Platform: templates and workflows loaded; a launch on a read-only connection refused; a PRODUCTION launch asks for the template's name typed; survey answers, extra vars and the launch-time password reach AAP in the POST body only (never the audit log or output); the job's events stream in (colour codes stripped) until it finishes; Stop cancels the job in AAP; the Infrastructure screen offers “Trust a private CA…”");
        }
        catch (Exception ex) { fail("Ansible screen → Automation Platform", ex); }
        finally { Dialogs.ConfirmForTests = confirmWas; AppData.Current.InfraProviders.Remove(c); }
    }

    private static void PrivateCa(Action<string> ok, Action<string, Exception?> fail)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var root = Ca("CN=Selftest Private Root", rootKey, null, null, now);
            using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var other = Ca("CN=Selftest Other Root", otherKey, null, null, now);
            using var interKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var inter = Ca("CN=Selftest Issuing CA", interKey, root, rootKey, now);
            using var server = Leaf("aap.example.test", inter, "1.3.6.1.5.5.7.3.1", now);
            using var clientOnly = Leaf("aap.example.test", root, "1.3.6.1.5.5.7.3.2", now);

            var pem = TlsPin.ReadCa(Encoding.ASCII.GetBytes(root.ExportCertificatePem() + "\n" + rootKey.ExportPkcs8PrivateKeyPem())).Pem;
            if (pem.Contains("PRIVATE KEY") || !pem.Contains("BEGIN CERTIFICATE")) throw new Exception("a private key was kept");
            if (TlsPin.ReadCa(root.RawData).Sha256 != TlsPin.Sha256(root)) throw new Exception("DER");
            foreach (var bad in new Func<object>[] { () => TlsPin.ReadCa(server.RawData), () => TlsPin.ReadCa(inter.RawData), () => TlsPin.ReadCa([1, 2, 3]), () => TlsPin.ReadCa([]) })
            {
                try { bad(); throw new Exception("accepted: " + bad.Method.Name); } catch (ArgumentException) { }
            }

            // The server sends its intermediate; only the trusted root anchors it.
            using var presented = new X509Chain();
            presented.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            presented.ChainPolicy.CustomTrustStore.Add(root);
            presented.ChainPolicy.ExtraStore.Add(inter);
            presented.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            presented.Build(server);
            var chainErr = SslPolicyErrors.RemoteCertificateChainErrors;
            if (!TlsPin.ChainsToCa(server, presented, chainErr, pem)) throw new Exception("a certificate issued under the private CA was refused");
            if (TlsPin.ChainsToCa(server, presented, chainErr | SslPolicyErrors.RemoteCertificateNameMismatch, pem)) throw new Exception("a host-name mismatch was forgiven");
            if (TlsPin.ChainsToCa(server, presented, chainErr, other.ExportCertificatePem())) throw new Exception("another CA was accepted");
            if (TlsPin.ChainsToCa(server, null, chainErr, pem)) throw new Exception("accepted without the intermediate");
            if (TlsPin.ChainsToCa(clientOnly, null, chainErr, pem)) throw new Exception("a client-only certificate was accepted for a server");

            TlsDecision seen = TlsDecision.Accept;
            var cb = TlsPin.Callback(() => "", () => pem, (_, d) => seen = d);
            if (!cb(new object(), server, presented, chainErr) || seen != TlsDecision.Accept) throw new Exception("callback with the CA");
            var pinned = TlsPin.Callback(() => new string('A', 64), () => pem, (_, d) => seen = d);
            if (pinned(new object(), server, presented, SslPolicyErrors.None) || seen != TlsDecision.Mismatch) throw new Exception("a pin didn't decide first");
            var plain = TlsPin.Callback(() => "", () => "", (_, d) => seen = d);
            if (plain(new object(), server, presented, chainErr) || seen != TlsDecision.NeedsTrust) throw new Exception("without a CA the chain error must stand");
            // A CA pinned by SHA-256 only (syslog, log sinks): the chain as SslStream builds it (system trust, the server's
            // certificates as extras). A forged leaf naming the issuing CA, signed with another key, still lists the real
            // CAs above it, so the pin must be checked by building the chain to it, not by finding its hash.
            static X509Chain AsSent(X509Certificate2 leaf, params X509Certificate2[] sent)
            {
                var c = new X509Chain();
                c.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                foreach (var x in sent) c.ChainPolicy.ExtraStore.Add(x);
                c.Build(leaf);
                return c;
            }
            using (var forgedKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {
                var req = new CertificateRequest("CN=aap.example.test", forgedKey, HashAlgorithmName.SHA256);
                req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
                var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("aap.example.test"); req.CertificateExtensions.Add(san.Build());
                using var forged = req.Create(inter.SubjectName, X509SignatureGenerator.CreateForECDsa(otherKey), now.AddHours(-1), now.AddDays(10), RandomNumberGenerator.GetBytes(8));
                using var sentReal = AsSent(server, inter, root);
                using var sentForged = AsSent(forged, inter, root);
                var rootPin = TlsPin.Sha256(root); var interPin = TlsPin.Sha256(inter);
                if (!sentForged.ChainElements.Skip(1).Any(e => TlsPin.Sha256(e.Certificate) == rootPin)) throw new Exception("test premise: the forged chain doesn't list the CA");
                if (TlsPin.ChainsToPinnedCa(forged, sentForged, chainErr, rootPin)) throw new Exception("a forged leaf under the pinned root CA was accepted");
                if (TlsPin.ChainsToPinnedCa(forged, sentForged, chainErr, interPin)) throw new Exception("a forged leaf under the pinned issuing CA was accepted");
                if (!TlsPin.ChainsToPinnedCa(server, sentReal, chainErr, rootPin)) throw new Exception("a real leaf under the pinned root CA was refused");
                if (!TlsPin.ChainsToPinnedCa(server, sentReal, chainErr, interPin)) throw new Exception("a real leaf under the pinned issuing CA was refused");
                if (TlsPin.ChainsToPinnedCa(server, sentReal, chainErr | SslPolicyErrors.RemoteCertificateNameMismatch, rootPin)) throw new Exception("pinned CA: a host-name mismatch was forgiven");
                if (TlsPin.ChainsToPinnedCa(server, sentReal, chainErr, TlsPin.Sha256(other))) throw new Exception("pinned CA: a CA not in the chain was accepted");
                if (TlsPin.ChainsToPinnedCa(clientOnly, AsSent(clientOnly, root), chainErr, rootPin)) throw new Exception("pinned CA: a client-only certificate was accepted");
            }
            ok("private CA (TLS): only a self-signed CA certificate valid today is accepted (PEM or DER; a server, an intermediate or junk refused) and a private key in the file is never kept; a certificate issued under it (through the intermediate the server sends) is accepted only for server authentication and the right host name, another CA is refused; a pin still decides first; without a CA a chain error stands (no skip-verify). A CA pinned by SHA-256 (syslog, log sinks): a forged leaf naming that CA is refused, a real one is accepted (root or issuing CA pinned)");
        }
        catch (Exception ex) { fail("private CA (TLS)", ex); }
    }

    private static X509Certificate2 Ca(string name, ECDsa key, X509Certificate2? issuer, ECDsa? issuerKey, DateTimeOffset now)
    {
        var req = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        if (issuer == null) return req.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
        using var signed = req.Create(issuer, now.AddHours(-2), now.AddDays(20), RandomNumberGenerator.GetBytes(8));
        return signed.CopyWithPrivateKey(key);
    }

    private static X509Certificate2 Leaf(string dns, X509Certificate2 issuer, string eku, DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=" + dns, key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(eku) }, false));
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName(dns);
        req.CertificateExtensions.Add(san.Build());
        return req.Create(issuer, now.AddHours(-1), now.AddDays(10), RandomNumberGenerator.GetBytes(8));
    }

    /// <summary>A controller API: AAP 2.5+ behind the gateway (/api/controller/v2/) or AWX (/api/v2/).</summary>
    private sealed class FakeAap(bool gateway) : HttpMessageHandler
    {
        private readonly string _root = gateway ? "/api/controller/v2/" : "/api/v2/";
        public List<string> Urls { get; } = new();
        public List<(string Path, JsonNode? Body)> Posts { get; } = new();
        public HashSet<int> Canceled { get; } = new();
        public int WithoutBearer;
        public bool Super, Synced, RedirectPing;
        private readonly Dictionary<int, int> _polls = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Urls.Add(req.RequestUri!.ToString());
            if (req.Headers.Authorization is not { Scheme: "Bearer" } auth) { WithoutBearer++; return Status(HttpStatusCode.Unauthorized); }
            if (auth.Parameter != Token) return Status(HttpStatusCode.Unauthorized, "{\"detail\":\"Authentication credentials were not provided.\"}");
            var path = req.RequestUri.AbsolutePath;
            var q = HttpUtility.ParseQueryString(req.RequestUri.Query);
            if (!path.StartsWith(_root)) return Status(HttpStatusCode.NotFound);
            var rel = path[_root.Length..];
            bool post = req.Method == HttpMethod.Post;
            JsonNode? body = req.Content == null ? null : JsonNode.Parse(await req.Content.ReadAsStringAsync(ct) is { Length: > 0 } t ? t : "{}");
            if (post) Posts.Add((path, body));
            if (rel == "ping/" && RedirectPing) return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://elsewhere.example.test/") } };
            if (rel.EndsWith("/stdout/")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("PLAY [all] ***\nPLAY RECAP\nweb01 : ok=2 changed=1\n", Encoding.UTF8, "text/plain") };
            int Poll(int id) => _polls[id] = _polls.GetValueOrDefault(id) + 1;
            JsonNode? r = rel switch
            {
                "ping/" => new JsonObject { ["version"] = gateway ? "4.6.2" : "24.6.1" },
                "me/" => Page(new JsonObject { ["username"] = "svc-dcx", ["is_superuser"] = Super, ["is_system_auditor"] = false }),
                "organizations/" => Page(new JsonObject { ["id"] = 1, ["name"] = "Example" }),
                "inventories/" => Page(new JsonObject { ["id"] = 2, ["name"] = "Production", ["kind"] = "", ["total_hosts"] = 3, ["hosts_with_active_failures"] = 0, ["total_groups"] = 2, ["summary_fields"] = new JsonObject { ["organization"] = new JsonObject { ["name"] = "Example" } } }),
                "hosts/" when q["page"] == "2" => PageN(null, Host(42, "db01")),
                "hosts/" => PageN(_root + "hosts/?page=2&page_size=200", Host(40, "web01"), Host(41, "web02")),
                "evil/" => PageN("https://evil.example.test" + _root + "evil/?page=2", new JsonObject { ["id"] = 1 }),
                "projects/" => Page(new JsonObject { ["id"] = 30, ["name"] = "Playbooks", ["status"] = "successful", ["scm_type"] = "git", ["scm_url"] = "https://git.example.test/ops/playbooks.git" }),
                "job_templates/" => Page(
                    Template(10, "Deploy web", false), Template(11, "Patch with survey", true), Template(12, "Long job", false)),
                "workflow_job_templates/" => Page(new JsonObject { ["id"] = 20, ["name"] = "Release", ["survey_enabled"] = false }),
                "unified_jobs/" => Page(
                    new JsonObject { ["id"] = 602, ["name"] = "Long job", ["type"] = "job", ["status"] = "running" },
                    new JsonObject { ["id"] = 599, ["name"] = "Deploy web", ["type"] = "job", ["status"] = "successful" },
                    new JsonObject { ["id"] = 598, ["name"] = "Inventory sync", ["type"] = "inventory_update", ["status"] = "successful" }),
                "job_templates/10/launch/" when !post => Launch(askLimit: true),
                "job_templates/12/launch/" when !post => Launch(askLimit: true),
                "job_templates/11/launch/" when !post => new JsonObject
                {
                    ["ask_limit_on_launch"] = true, ["ask_variables_on_launch"] = true, ["ask_job_type_on_launch"] = true, ["survey_enabled"] = true,
                    ["can_start_without_user_input"] = false, ["passwords_needed_to_start"] = new JsonArray("ssh_password"), ["variables_needed_to_start"] = new JsonArray("version"),
                },
                "job_templates/11/survey_spec/" => new JsonObject
                {
                    ["spec"] = new JsonArray(
                        new JsonObject { ["variable"] = "version", ["question_name"] = "Version", ["type"] = "text", ["required"] = true, ["default"] = "1.0" },
                        new JsonObject { ["variable"] = "db_pw", ["question_name"] = "DB password", ["type"] = "password", ["required"] = true, ["default"] = "" },
                        new JsonObject { ["variable"] = "bad name;", ["question_name"] = "Ignored", ["type"] = "text" }),
                },
                "job_templates/10/launch/" => new JsonObject { ["job"] = 600, ["id"] = 600 },
                "job_templates/11/launch/" => new JsonObject { ["job"] = 601, ["id"] = 601 },
                "job_templates/12/launch/" => new JsonObject { ["job"] = 603, ["id"] = 603 },
                "workflow_job_templates/20/launch/" when !post => Launch(askLimit: false),
                "workflow_job_templates/20/launch/" => new JsonObject { ["workflow_job"] = 800, ["id"] = 800 },
                "workflow_jobs/800/" => new JsonObject { ["id"] = 800, ["status"] = Poll(800) > 1 ? "successful" : "running" },
                "workflow_jobs/800/workflow_nodes/" => Page(new JsonObject { ["id"] = 1, ["summary_fields"] = new JsonObject { ["job"] = new JsonObject { ["name"] = "Deploy web", ["status"] = "successful" } } }),
                "projects/30/update/" => Synced2(),
                "project_updates/700/" => new JsonObject { ["id"] = 700, ["status"] = "successful" },
                "jobs/602/cancel/" or "jobs/603/cancel/" => Cancel(int.Parse(rel.Split('/')[1])),
                "jobs/602/" or "jobs/603/" => new JsonObject { ["status"] = Canceled.Contains(int.Parse(rel.Split('/')[1])) ? "canceled" : "running" },
                _ when rel.StartsWith("jobs/") && rel.EndsWith("/job_events/") => Events(int.Parse(q["counter__gt"] ?? "0")),
                _ when rel.StartsWith("jobs/") && rel.Split('/').Length == 3 => new JsonObject { ["status"] = Poll(int.Parse(rel.Split('/')[1])) > 2 ? "successful" : "running" },
                _ => null,
            };
            if (r == null) return Status(HttpStatusCode.NotFound, "{\"detail\":\"Not found.\"}");
            return new HttpResponseMessage(post ? HttpStatusCode.Created : HttpStatusCode.OK) { Content = new StringContent(r.ToJsonString(), Encoding.UTF8, "application/json") };
        }

        private JsonNode Synced2() { Synced = true; return new JsonObject { ["project_update"] = 700, ["id"] = 700 }; }
        private JsonNode Cancel(int id) { Canceled.Add(id); return new JsonObject(); }

        private static JsonNode Events(int after)
        {
            var all = new[] { (1, "PLAY [db] *****"), (2, "\u001b[0;32mok: [db01]\u001b[0m"), (3, "PLAY RECAP") };
            return Page(all.Where(e => e.Item1 > after).Select(e => new JsonObject { ["counter"] = e.Item1, ["stdout"] = e.Item2 }).ToArray());
        }

        private static JsonObject Launch(bool askLimit) => new()
        {
            ["ask_limit_on_launch"] = askLimit, ["ask_variables_on_launch"] = false, ["ask_job_type_on_launch"] = false, ["survey_enabled"] = false,
            ["can_start_without_user_input"] = true, ["passwords_needed_to_start"] = new JsonArray(), ["variables_needed_to_start"] = new JsonArray(),
        };

        private static JsonObject Host(int id, string name) => new() { ["id"] = id, ["name"] = name, ["enabled"] = true, ["summary_fields"] = new JsonObject { ["inventory"] = new JsonObject { ["name"] = "Production" } } };

        private static JsonObject Template(int id, string name, bool survey) => new()
        {
            ["id"] = id, ["name"] = name, ["playbook"] = "site.yml", ["survey_enabled"] = survey,
            ["summary_fields"] = new JsonObject { ["project"] = new JsonObject { ["name"] = "Playbooks" }, ["inventory"] = new JsonObject { ["name"] = "Production" } },
        };

        private static JsonNode Page(params JsonObject[] items) => PageN(null, items);
        private static JsonNode PageN(string? next, params JsonObject[] items) => new JsonObject { ["count"] = items.Length, ["next"] = next, ["results"] = new JsonArray(items) };
        private static HttpResponseMessage Status(HttpStatusCode s, string body = "{}") => new(s) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
