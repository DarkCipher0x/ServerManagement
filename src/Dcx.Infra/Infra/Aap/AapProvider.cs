using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text.Json.Nodes;
using DcxManager.Services;

namespace DcxManager.Infra.Aap;

/// <summary>
/// Red Hat Ansible Automation Platform (automation controller) and AWX on the Infrastructure screen (0.6.55, ADR-125).
/// <list type="bullet">
/// <item><b>Security:</b> https only; a Bearer token (an AAP API token or OAuth application token) from the vault, read per
/// request and sent only in the Authorization header; the certificate checked by Windows, pinned on first use, or chained
/// to a private root CA trusted for this connection only — never "ignore errors"; read-only until "Allow changes"; AAP's
/// own roles and the token's scope decide what it may do (a 403 is shown as such); a superuser token is warned about.</item>
/// <item><b>Reads:</b> organizations, inventories, hosts, projects, job templates, workflow job templates and recent jobs,
/// and a job's output.</item>
/// <item><b>Changes</b> (each followed to its end): launch a job template or workflow (limit and check mode when the
/// template asks for them; a template with a survey or launch-time passwords is launched from the Ansible screen, where
/// they are asked for), sync a project, cancel a job.</item>
/// </list>
/// </summary>
public sealed class AapProvider : IInfraProvider, IPrivateCaTrust
{
    public static readonly ProviderKind Descriptor = new(
        "aap", "Red Hat Ansible Automation Platform / AWX (controller API)",
        "Red Hat Ansible Automation Platform / AWX…",
        "Automation",
        () => new ProviderConfig { Kind = "aap", Name = "Automation Platform", Endpoint = "https://aap.lan" },
        (c, h) => new AapProvider(c, h),
        ["All", "organization", "inventory", "host", "project", "job template", "workflow", "job"],
        "AUTOMATION PLATFORM ADDRESS (https only; the platform gateway for AAP 2.5+, the controller for 2.4 or AWX)", AapClient.ValidateEndpoint,
        "API TOKEN (a vault credential: the token is its password; the user name is not used)", NeedsUser: false,
        "Create the token in AAP: your user → API tokens (AAP 2.5+), or Users → Tokens (2.4 / AWX). Least privilege: a dedicated user with the Auditor role " +
        "and a Read-scoped token to look; give it Execute on the templates you want to launch from here and a Write-scoped token. A superuser's token works but is warned about. " +
        "The certificate is checked by Windows; for a private CA, right-click the provider → “Trust a private CA…”; a self-signed certificate is pinned on first use. " +
        "The token is only ever sent in the Authorization header.",
        PinsTls: true, Fields: []);

    private readonly ProviderConfig _c;
    private readonly HttpMessageHandler _handler;
    private AapClient? _client;

    public ProviderConfig Config => _c;
    public string Where => _c.Endpoint;
    public NetClass? NetworkClass => NetworkPolicy.Classify(_c.Endpoint);
    public string LastSeenSha256 { get; private set; } = "";
    public TlsDecision LastTls { get; private set; } = TlsDecision.Accept;
    public TimeSpan VerifyFor { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan PollEvery { get; set; } = TimeSpan.FromSeconds(3);
    public int HostCap { get; set; } = 2000;

    public AapProvider(ProviderConfig c, HttpMessageHandler? handler = null)
    {
        _c = c;
        handler ??= TlsPin.Handler(() => _c.TlsSha256, () => _c.TlsCaPem, (sha, d) => { LastSeenSha256 = sha; LastTls = d; });
        _handler = Signed(c, handler);
    }

    /// <summary>The token from the vault on each request, as a Bearer header only (ADR-096: it may live in Bitwarden or
    /// Password Safe).</summary>
    public static HttpMessageHandler Signed(ProviderConfig c, HttpMessageHandler inner) =>
        new CredentialAuthHandler(() => c.CredentialId, "Automation Platform " + c.Name, (req, cred) =>
        {
            if (cred.Secret.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cred.Secret.Trim());
        }, inner);

    /// <summary>The client, its API found on first use (shared with the Ansible screen through <see cref="ClientAsync"/>).</summary>
    public async Task<AapClient> ClientAsync(CancellationToken ct)
    {
        if (_client is { Root.Length: > 0 }) return _client;
        _client ??= new AapClient(_c.Endpoint, _handler, disposeHandler: false);
        await _client.DiscoverAsync(ct);
        return _client;
    }

    private static string S(JsonNode? o, string k) => AapClient.S(o, k);
    private static Dictionary<string, string> Props(JsonObject o) => o.Where(kv => kv.Value is JsonValue).Take(60).ToDictionary(kv => kv.Key, kv => Redaction.Mask(AapClient.Clean(kv.Value!.ToString(), 400)));

    public async Task<ProviderCaps> DetectAsync(CancellationToken ct)
    {
        if (AapClient.ValidateEndpoint(_c.Endpoint) is { } bad) return ProviderCaps.Unreachable(bad);
        if (!ExternalCredentials.HasSecret(AppData.Current.FindCredential(_c.CredentialId))) return ProviderCaps.Unreachable("choose a vault credential whose password is the AAP API token");
        try
        {
            var api = await ClientAsync(ct);
            var me = (await api.GetAsync("me/", ct))?["results"]?[0];
            var notes = new List<string>();
            bool super = S(me, "is_superuser") == "true", auditor = S(me, "is_system_auditor") == "true";
            if (super) notes.Add("⚠ This token belongs to a superuser: a dedicated user with the Auditor role, plus Execute on the templates you launch from here, is safer.");
            if (auditor && !super) notes.Add("This user is a system auditor: it can read everything but launches will be refused.");
            if (_c.TlsCaPem.Length > 0) notes.Add("Certificate checked against the private CA " + TlsPin.DescribeCa(_c.TlsCaPem));
            var where = api.Gateway ? "Ansible Automation Platform 2.5+ (platform gateway)" : "automation controller / AWX";
            return new ProviderCaps(true, true, !auditor || super, api.Version, $"{where} {api.Version} · user {AapClient.Clean(S(me, "username"), 80)}", notes);
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException || LastTls != TlsDecision.Accept)
        {
            if (_c.TlsCaPem.Length > 0 && _c.TlsSha256.Length == 0)
                return ProviderCaps.Unreachable($"the certificate (SHA-256 {TlsPin.Pretty(LastSeenSha256)}) doesn't chain to the private CA you trusted for this connection, isn't for this host name, or has expired.");
            return ProviderCaps.Unreachable(TlsPin.UntrustedMessage(LastTls, LastSeenSha256) + " (Or trust your organisation's CA: right-click → “Trust a private CA…”.)");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UnauthorizedAccessException or InvalidOperationException)
        {
            return ProviderCaps.Unreachable(ex is TaskCanceledException ? "timed out" : ex.Message);
        }
    }

    public async Task<IReadOnlyList<InfraObject>> InventoryAsync(CancellationToken ct)
    {
        var api = await ClientAsync(ct);
        var list = new List<InfraObject>();
        async Task Try(Func<Task> f) { try { await f(); } catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException) { } }
        string Name(JsonNode? o) => AapClient.Clean(S(o, "name"), 200);
        string Of(JsonNode? o, string k) => AapClient.Clean(S(o?["summary_fields"]?[k], "name"), 200);
        await Try(async () =>
        {
            foreach (var o in await api.ListAsync("organizations/", 500, ct))
                list.Add(new InfraObject("org:" + S(o, "id"), "organization", Name(o), "active", "", AapClient.Clean(S(o, "description"), 200), Props(o)));
        });
        await Try(async () =>
        {
            foreach (var i in await api.ListAsync("inventories/", 1000, ct))
                list.Add(new InfraObject("inv:" + S(i, "id"), "inventory", Name(i), S(i, "has_active_failures") == "true" ? "failed hosts" : "active", Of(i, "organization"),
                    $"{(S(i, "kind") is { Length: > 0 } k ? k : "inventory")} · {S(i, "total_hosts")} hosts ({S(i, "hosts_with_active_failures")} failing) · {S(i, "total_groups")} groups", Props(i)));
        });
        await Try(async () =>
        {
            foreach (var h in await api.ListAsync("hosts/", HostCap, ct))
                list.Add(new InfraObject("host:" + S(h, "id"), "host", Name(h), S(h, "enabled") == "false" ? "disabled" : S(h?["summary_fields"]?["last_job"], "status") is { Length: > 0 } st ? st : "enabled", Of(h, "inventory"),
                    $"last job {S(h?["summary_fields"]?["last_job"], "finished")}".Trim(), Props(h!)));
        });
        await Try(async () =>
        {
            foreach (var p in await api.ListAsync("projects/", 1000, ct))
                list.Add(new InfraObject("project:" + S(p, "id"), "project", Name(p), S(p, "status") is { Length: > 0 } st ? st : "never updated", Of(p, "organization"),
                    $"{S(p, "scm_type")} · {Redaction.Mask(AapClient.Clean(S(p, "scm_url"), 200))} · {S(p, "scm_branch")} · updated {S(p, "last_updated")}".Trim(' ', '·'), Props(p)));
        });
        await Try(async () =>
        {
            foreach (var t in await api.ListAsync("job_templates/", 2000, ct))
                list.Add(new InfraObject("jt:" + S(t, "id"), "job template", Name(t), S(t?["summary_fields"]?["last_job"], "status") is { Length: > 0 } st ? st : "never run", Of(t, "project"),
                    $"{AapClient.Clean(S(t, "playbook"), 200)} · inventory {Of(t, "inventory")}{(S(t, "survey_enabled") == "true" ? " · survey" : "")}", Props(t!)));
        });
        await Try(async () =>
        {
            foreach (var w in await api.ListAsync("workflow_job_templates/", 1000, ct))
                list.Add(new InfraObject("wf:" + S(w, "id"), "workflow", Name(w), S(w?["summary_fields"]?["last_job"], "status") is { Length: > 0 } st ? st : "never run", Of(w, "organization"),
                    AapClient.Clean(S(w, "description"), 200) + (S(w, "survey_enabled") == "true" ? " · survey" : ""), Props(w!)));
        });
        await Try(async () =>
        {
            // Newest first; inventory updates and system jobs aren't shown (they have no actions here).
            foreach (var j in (await api.ListAsync("unified_jobs/?order_by=-id", 100, ct)).Where(j => S(j, "type") is "job" or "workflow_job" or "project_update").Take(50))
            {
                var kind = S(j, "type") switch { "workflow_job" => "wfjob", "project_update" => "pu", _ => "job" };
                list.Add(new InfraObject($"{kind}:{S(j, "id")}", "job", $"{S(j, "id")} · {Name(j)}", S(j, "status"), S(j, "type").Replace('_', ' '),
                    $"started {S(j, "started")} · {S(j, "elapsed")} s · by {AapClient.Clean(S(j?["summary_fields"]?["created_by"], "username"), 80)}".Trim(), Props(j!)));
            }
        });
        return list;
    }

    // ---- actions ------------------------------------------------------------------------------------------------------

    public static readonly InfraAction Launch = new("launch", "▶ Launch…", true, Consequence.ServiceInterruption, null,
        "Launches the template in Automation Platform and follows the job to its end. It runs with the template's own inventory, credentials and settings; " +
        "a limit and check mode apply only when the template asks for them on launch.")
    {
        Inputs = new[]
        {
            new InfraInput("limit", "Limit (host pattern)", Hint: "empty = the template's own limit", Required: false),
            new InfraInput("mode", "Mode", "run", "check = Ansible's dry run (only when the template prompts for the job type)", Options: ["run", "check"]),
        },
    };
    public static readonly InfraAction Sync = new("sync", "⟳ Sync project", true, Consequence.None, null, "Updates the project from its source control now (a project update; followed to its end).");
    public static readonly InfraAction Cancel = new("cancel", "■ Cancel job", true, Consequence.ServiceInterruption, null, "Asks Automation Platform to cancel the running job; tasks already done stay done.");
    public static readonly InfraAction Output = new("output", "☰ Output", false, Consequence.None, null, "The job's output as plain text (secrets masked).");
    public static readonly InfraAction Details = new("details", "ⓘ All fields", false, Consequence.None, null, "Every field Automation Platform reported for this item (secrets masked).");

    public IReadOnlyList<InfraAction> ActionsFor(InfraObject o) => o.Kind switch
    {
        "job template" or "workflow" => new[] { Launch, Details },
        "project" => new[] { Sync, Details },
        "job" => new[] { Output, Cancel, Details },
        _ => new[] { Details },
    };

    public string? Forbidden(InfraAction a, InfraObject o, ProviderCaps caps) => a.Id switch
    {
        "launch" when o.Props.GetValueOrDefault("survey_enabled") == "true" => "it has a survey: launch it from Ansible → Automation Platform, where the questions are asked",
        "cancel" when AapClient.Finished(o.Status) => "the job has finished",
        "output" when o.Id.StartsWith("wfjob:") => "a workflow has no output of its own (see its jobs)",
        _ => null,
    };

    public Task<ActionResult> RunAsync(InfraAction a, InfraObject o, CancellationToken ct) => RunAsync(a, o, new Dictionary<string, string>(), ct);

    public async Task<ActionResult> RunAsync(InfraAction a, InfraObject o, IReadOnlyDictionary<string, string> input, CancellationToken ct)
    {
        foreach (var i in a.Inputs) if (i.Validate(input.GetValueOrDefault(i.Name) ?? "") is { } bad) return new ActionResult(false, false, "refused: " + bad);
        if (a.Id == "details") return new ActionResult(true, true, "fields", string.Join("\n", o.Props.OrderBy(p => p.Key).Select(p => $"{p.Key,-32} {p.Value}")));
        var parts = o.Id.Split(':');
        int id;
        try { id = AapClient.Id(parts.Length == 2 ? parts[1] : ""); } catch (InvalidOperationException) { return new ActionResult(false, false, "refused: unexpected id"); }
        try
        {
            var api = await ClientAsync(ct);
            switch (a.Id, parts[0])
            {
                case ("launch", "jt" or "wf"):
                {
                    bool wf = parts[0] == "wf";
                    var info = await api.LaunchInfoAsync(id, wf, ct);
                    if (info.Survey.Count > 0 || info.PasswordsNeeded.Count > 0 || info.VariablesNeeded.Count > 0)
                        return new ActionResult(false, false, "refused: this template asks for a survey, variables or passwords at launch: launch it from Ansible → Automation Platform");
                    JsonObject body;
                    try { body = AapClient.LaunchBody(info, new AapClient.Launch(input.GetValueOrDefault("limit") ?? "", input.GetValueOrDefault("mode") == "check"), wf); }
                    catch (ArgumentException ex) { return new ActionResult(false, false, "refused: " + ex.Message); }
                    var job = await api.LaunchAsync(id, wf, body, ct);
                    AuditLog.Write("you", "infra:" + _c.Name, "AAP launch", $"{o.Name} · job {job}{(body.ContainsKey("limit") ? " · limit " + body["limit"] : "")}{(body.ContainsKey("job_type") ? " · check" : "")}");
                    return await Follow(api, wf ? AapClient.JobKind.WorkflowJob : AapClient.JobKind.Job, job, ct);
                }
                case ("sync", "project"):
                {
                    var r = await api.PostAsync($"projects/{id}/update/", new JsonObject(), ct);
                    var pu = AapClient.Id(S(r, "project_update") is { Length: > 0 } x ? x : S(r, "id"));
                    return await Follow(api, AapClient.JobKind.ProjectUpdate, pu, ct);
                }
                case ("cancel", "job" or "wfjob" or "pu"):
                {
                    var k = Kind(parts[0]);
                    await api.CancelAsync(k, id, ct);
                    var until = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Min(60, VerifyFor.TotalSeconds));
                    string st = "";
                    while (DateTime.UtcNow < until) { (st, _) = await api.StatusAsync(k, id, ct); if (AapClient.Finished(st)) break; await Task.Delay(PollEvery, ct); }
                    return st == "canceled" ? new ActionResult(true, true, $"verified: job {id} was canceled") : new ActionResult(true, false, $"cancel requested; job {id} is “{st}”");
                }
                case ("output", "job" or "pu"):
                    return new ActionResult(true, true, "output", Redaction.Mask(await api.StdoutAsync(Kind(parts[0]), id, ct)));
                default: return new ActionResult(false, false, "refused: not available for this item");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or UnauthorizedAccessException) { return new ActionResult(false, false, "refused: " + ex.Message); }
    }

    private static AapClient.JobKind Kind(string prefix) => prefix switch { "wfjob" => AapClient.JobKind.WorkflowJob, "pu" => AapClient.JobKind.ProjectUpdate, _ => AapClient.JobKind.Job };

    /// <summary>Follows a job to its end: verified only when it finished "successful". The last lines of output come back.</summary>
    private async Task<ActionResult> Follow(AapClient api, AapClient.JobKind k, int id, CancellationToken ct)
    {
        var until = DateTime.UtcNow + VerifyFor;
        string st = "";
        while (DateTime.UtcNow < until)
        {
            (st, _) = await api.StatusAsync(k, id, ct);
            if (AapClient.Finished(st)) break;
            await Task.Delay(PollEvery, ct);
        }
        string tail = "";
        try
        {
            tail = k == AapClient.JobKind.WorkflowJob ? string.Join("\n", await api.WorkflowNodesAsync(id, ct))
                : string.Join("\n", (await api.StdoutAsync(k, id, ct)).Split('\n').TakeLast(200));
        }
        catch (InvalidOperationException) { }
        var what = k switch { AapClient.JobKind.WorkflowJob => "workflow job", AapClient.JobKind.ProjectUpdate => "project update", _ => "job" };
        return st == "successful" ? new ActionResult(true, true, $"verified: {what} {id} finished successfully", Redaction.Mask(tail))
             : AapClient.Finished(st) ? new ActionResult(true, false, $"{what} {id} ended “{st}”: see its output (right-click the job → Output) or AAP → Jobs → {id}", Redaction.Mask(tail))
             : new ActionResult(true, false, $"{what} {id} is still “{st}”; follow it in Ansible → Automation Platform or AAP → Jobs → {id}");
    }
}
