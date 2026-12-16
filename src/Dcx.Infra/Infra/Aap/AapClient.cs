using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DcxManager.Services;

namespace DcxManager.Infra.Aap;

/// <summary>
/// The REST client for Red Hat Ansible Automation Platform's automation controller and AWX (0.6.55, ADR-125). One client
/// serves both screens: the Infrastructure provider (<see cref="AapProvider"/>) and the Ansible screen's Automation Platform
/// panel.
/// <list type="bullet">
/// <item><b>Which API:</b> found, not configured — AAP 2.5+ serves the controller behind the platform gateway at
/// <c>/api/controller/v2/</c>; AAP 2.4 and AWX at <c>/api/v2/</c>. <see cref="DiscoverAsync"/> tries them in that order.</item>
/// <item><b>Security:</b> https only; the handler it is given signs each request (a Bearer token from the vault) and checks
/// the certificate (Windows, a pin or a private CA); paths are built from validated numbers only; a <c>next</c> link is
/// followed only while it stays under the API root on the same server; redirects are never followed (the offline-mode
/// handler turns them off); answers are capped in size.</item>
/// </list>
/// </summary>
public sealed class AapClient : IDisposable
{
    public const long MaxBody = 16 * 1024 * 1024;
    private static readonly string[] Roots = ["/api/controller/v2/", "/api/v2/"];
    private static readonly Regex IdRx = new("^[0-9]{1,10}$");

    private readonly HttpClient _http;

    /// <summary>The API root found by <see cref="DiscoverAsync"/> ("/api/controller/v2/" or "/api/v2/"); "" before.</summary>
    public string Root { get; private set; } = "";
    /// <summary>True when the controller is reached through the AAP 2.5+ platform gateway.</summary>
    public bool Gateway => Root == Roots[0];
    public string Version { get; private set; } = "";

    public AapClient(string endpoint, HttpMessageHandler handler, bool disposeHandler = true)
    {
        if (ValidateEndpoint(endpoint) is { } bad) throw new ArgumentException(bad);
        _http = new HttpClient(handler, disposeHandler) { BaseAddress = new Uri(endpoint.Trim().TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(60), MaxResponseContentBufferSize = MaxBody };
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public static string? ValidateEndpoint(string url) =>
        !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ? "Enter the Automation Platform address, e.g. https://aap.example.lan"
        : u.Scheme != Uri.UriSchemeHttps ? "Automation Platform must be reached over https (the token would otherwise travel in clear text)."
        : u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0 ? "Enter only the address (no user name, query or #fragment)."
        : u.AbsolutePath.Trim('/').Length > 0 ? "Enter the server's address without a path (the API is found by itself)."
        : null;

    /// <summary>A record id from the API, or an exception (nothing else is ever put into a path).</summary>
    public static int Id(string s) => IdRx.IsMatch(s) && int.TryParse(s, out var i) && i > 0 ? i : throw new InvalidOperationException("unexpected id");

    /// <summary>Finds the API root and the version. Throws <see cref="HttpRequestException"/> (TLS, network),
    /// <see cref="UnauthorizedAccessException"/> (401 / 403) or <see cref="InvalidOperationException"/> (no controller API).</summary>
    public async Task DiscoverAsync(CancellationToken ct)
    {
        foreach (var root in Roots)
        {
            using var r = await _http.GetAsync(root.TrimStart('/') + "ping/", ct);
            if (r.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed || (int)r.StatusCode is >= 300 and < 400) continue;
            var text = await r.Content.ReadAsStringAsync(ct);
            Throw(r, text);
            if (Parse(text) is JsonObject o && o["version"] is JsonValue v)
            {
                Root = root;
                Version = Clean(v.ToString(), 40);
                return;
            }
        }
        throw new InvalidOperationException("no automation controller API here (tried /api/controller/v2/ and /api/v2/)");
    }

    private void NeedRoot() { if (Root.Length == 0) throw new InvalidOperationException("the API hasn't been found yet"); }

    /// <summary>GET a path under the API root ("job_templates/12/launch/").</summary>
    public async Task<JsonNode?> GetAsync(string rel, CancellationToken ct)
    {
        NeedRoot();
        using var r = await _http.GetAsync(Root.TrimStart('/') + rel, ct);
        var text = await r.Content.ReadAsStringAsync(ct);
        Throw(r, text);
        return Parse(text);
    }

    /// <summary>POST a JSON body to a path under the API root. Accepted answers (200, 201, 202, 204) return their body.</summary>
    public async Task<JsonNode?> PostAsync(string rel, JsonObject body, CancellationToken ct)
    {
        NeedRoot();
        using var req = new HttpRequestMessage(HttpMethod.Post, Root.TrimStart('/') + rel) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        using var r = await _http.SendAsync(req, ct);
        var text = await r.Content.ReadAsStringAsync(ct);
        Throw(r, text);
        return Parse(text);
    }

    /// <summary>Every result of a paged list (page_size 200), up to <paramref name="cap"/> items. A <c>next</c> link is
    /// followed only when it is a path under this API root (never another server, never a full URL elsewhere).</summary>
    public async Task<List<JsonObject>> ListAsync(string rel, int cap, CancellationToken ct)
    {
        NeedRoot();
        var list = new List<JsonObject>();
        string? path = Root.TrimStart('/') + rel + (rel.Contains('?') ? "&" : "?") + "page_size=200";
        for (int pages = 0; path != null && list.Count < cap && pages < 100; pages++)
        {
            using var r = await _http.GetAsync(path, ct);
            var text = await r.Content.ReadAsStringAsync(ct);
            Throw(r, text);
            var n = Parse(text);
            foreach (var o in (n?["results"] as JsonArray ?? []).OfType<JsonObject>()) { if (list.Count >= cap) break; list.Add(o); }
            path = NextPath(S(n, "next"));
        }
        return list;
    }

    /// <summary>The relative path of a <c>next</c> link, or null when there is none or it leaves this API.</summary>
    public string? NextPath(string next)
    {
        if (next.Length == 0) return null;
        if (Uri.TryCreate(next, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https")
        {
            if (!string.Equals(abs.GetLeftPart(UriPartial.Authority), _http.BaseAddress!.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)) return null;
            next = abs.PathAndQuery;
        }
        if (!next.StartsWith(Root, StringComparison.Ordinal) || next.Contains("..") || next.Contains("//") || next.Any(char.IsControl)) return null;
        return next.TrimStart('/');
    }

    // ---- launching and following --------------------------------------------------------------------------------------

    /// <summary>What a template asks for before it can run (GET …/launch/), and its survey.</summary>
    public sealed record LaunchInfo(bool AskLimit, bool AskVariables, bool AskJobType, bool CanStartAlone, IReadOnlyList<string> PasswordsNeeded, IReadOnlyList<string> VariablesNeeded, IReadOnlyList<SurveyQuestion> Survey);

    /// <param name="HasStoredSecret">A password question whose default AAP keeps (it shows only "$encrypted$"): left empty, AAP uses it.</param>
    public sealed record SurveyQuestion(string Variable, string Question, string Type, bool Required, string Default, IReadOnlyList<string> Choices, bool HasStoredSecret = false)
    {
        public bool Secret => Type == "password";
    }

    private static readonly Regex VariableRx = new("^[A-Za-z_][A-Za-z0-9_]{0,99}$");

    /// <summary>The launch metadata of a job template (<paramref name="workflow"/> false) or a workflow job template.</summary>
    public async Task<LaunchInfo> LaunchInfoAsync(int templateId, bool workflow, CancellationToken ct)
    {
        var kind = workflow ? "workflow_job_templates" : "job_templates";
        var l = await GetAsync($"{kind}/{templateId}/launch/", ct);
        static IReadOnlyList<string> Names(JsonNode? a) => (a as JsonArray ?? []).Select(x => x?.ToString() ?? "").Where(x => VariableRx.IsMatch(x)).ToList();
        var survey = new List<SurveyQuestion>();
        if (S(l, "survey_enabled") == "true")
        {
            var spec = await GetAsync($"{kind}/{templateId}/survey_spec/", ct);
            foreach (var q in (spec?["spec"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var v = S(q, "variable");
                if (!VariableRx.IsMatch(v)) continue;
                var choices = q["choices"] is JsonArray ca ? ca.Select(x => x?.ToString() ?? "").ToList() : S(q, "choices").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                var type = S(q, "type");
                // AAP returns "$encrypted$" as a password question's default: it means "keep the stored one", never a value to show.
                survey.Add(new SurveyQuestion(v, Clean(S(q, "question_name"), 200), type, S(q, "required") == "true", type == "password" ? "" : Clean(S(q, "default"), 1000), choices, type == "password" && S(q, "default").Length > 0));
            }
        }
        return new LaunchInfo(S(l, "ask_limit_on_launch") == "true", S(l, "ask_variables_on_launch") == "true", S(l, "ask_job_type_on_launch") == "true",
            S(l, "can_start_without_user_input") == "true", Names(l?["passwords_needed_to_start"]), Names(l?["variables_needed_to_start"]), survey);
    }

    /// <summary>What a launch sends. Survey answers and extra vars travel only in the POST body; passwords too.</summary>
    public sealed record Launch(string Limit = "", bool Check = false, string ExtraVars = "", IReadOnlyDictionary<string, string>? Answers = null, IReadOnlyDictionary<string, string>? Passwords = null);

    /// <summary>The body of a launch, refusing what the template doesn't ask for (AAP would ignore it silently).</summary>
    public static JsonObject LaunchBody(LaunchInfo info, Launch l, bool workflow)
    {
        var body = new JsonObject();
        if (l.Limit.Trim().Length > 0)
        {
            if (!info.AskLimit) throw new ArgumentException("This template doesn't ask for a limit on launch (turn on “Prompt on launch” for Limit in AAP).");
            if (l.Limit.Length > 1000 || l.Limit.Any(char.IsControl)) throw new ArgumentException("A limit is one line of host patterns.");
            body["limit"] = l.Limit.Trim();
        }
        if (l.Check)
        {
            if (workflow || !info.AskJobType) throw new ArgumentException("This template doesn't ask for the job type on launch, so it can't be run in check mode from here.");
            body["job_type"] = "check";
        }
        var vars = new JsonObject();
        if (l.ExtraVars.Trim().Length > 0)
        {
            if (!info.AskVariables && info.Survey.Count == 0) throw new ArgumentException("This template doesn't ask for extra variables on launch.");
            if (!info.AskVariables) throw new ArgumentException("This template takes only its survey's answers, not other extra variables.");
            JsonNode? parsed;
            try { parsed = JsonNode.Parse(l.ExtraVars.Trim()); } catch (System.Text.Json.JsonException) { parsed = null; }
            if (parsed is not JsonObject po) throw new ArgumentException("Extra variables are a JSON object, e.g. {\"version\": \"1.2\"}.");
            foreach (var kv in po.ToList()) { if (!VariableRx.IsMatch(kv.Key)) throw new ArgumentException($"“{kv.Key}” isn't a variable name."); po.Remove(kv.Key); vars[kv.Key] = kv.Value; }
        }
        foreach (var q in info.Survey)
        {
            var a = l.Answers?.GetValueOrDefault(q.Variable) ?? "";
            if (a.Length == 0)
            {
                if (q.Secret) { if (q.Required && !q.HasStoredSecret) throw new ArgumentException($"The survey question “{q.Question}” needs an answer."); continue; }
                a = q.Default;
                if (a.Length == 0) { if (q.Required) throw new ArgumentException($"The survey question “{q.Question}” needs an answer."); continue; }
            }
            if (q.Type is "multiplechoice" && q.Choices.Count > 0 && !q.Choices.Contains(a)) throw new ArgumentException($"“{q.Question}” must be one of: {string.Join(", ", q.Choices)}.");
            vars[q.Variable] = q.Type switch
            {
                "integer" when long.TryParse(a, out var i) => JsonValue.Create(i),
                "float" when double.TryParse(a, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) => JsonValue.Create(f),
                "integer" or "float" => throw new ArgumentException($"“{q.Question}” must be a number."),
                "multiselect" => new JsonArray(a.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                _ => JsonValue.Create(a),
            };
        }
        foreach (var v in info.VariablesNeeded) if (!vars.ContainsKey(v)) throw new ArgumentException($"The template needs the variable “{v}”.");
        if (vars.Count > 0) body["extra_vars"] = vars;
        foreach (var p in info.PasswordsNeeded)
        {
            var pw = l.Passwords?.GetValueOrDefault(p) ?? "";
            if (pw.Length == 0) throw new ArgumentException($"The template's credential needs “{p}” at launch.");
            body[p] = pw;
        }
        return body;
    }

    /// <summary>Launches; returns the new job's id (a workflow job's for a workflow).</summary>
    public async Task<int> LaunchAsync(int templateId, bool workflow, JsonObject body, CancellationToken ct)
    {
        var r = await PostAsync($"{(workflow ? "workflow_job_templates" : "job_templates")}/{templateId}/launch/", body, ct);
        return Id(S(r, workflow ? "workflow_job" : "job") is { Length: > 0 } j ? j : S(r, "id"));
    }

    /// <summary>The kinds of unified job this client follows, and their API collections.</summary>
    public enum JobKind { Job, WorkflowJob, ProjectUpdate }

    public static string Collection(JobKind k) => k switch { JobKind.WorkflowJob => "workflow_jobs", JobKind.ProjectUpdate => "project_updates", _ => "jobs" };

    public static bool Finished(string status) => status is "successful" or "failed" or "error" or "canceled";

    public async Task<(string Status, JsonNode? Job)> StatusAsync(JobKind k, int id, CancellationToken ct)
    {
        var j = await GetAsync($"{Collection(k)}/{id}/", ct);
        return (S(j, "status"), j);
    }

    /// <summary>The output lines after event <paramref name="afterCounter"/> (jobs and project updates), and the last counter.</summary>
    public async Task<(List<string> Lines, int Last)> EventsAsync(JobKind k, int id, int afterCounter, CancellationToken ct)
    {
        if (k == JobKind.WorkflowJob) return ([], afterCounter);
        var events = await ListAsync($"{Collection(k)}/{id}/{(k == JobKind.Job ? "job_events" : "events")}/?order_by=counter&counter__gt={afterCounter}", 2000, ct);
        var lines = new List<string>();
        int last = afterCounter;
        foreach (var e in events)
        {
            if (int.TryParse(S(e, "counter"), out var c) && c > last) last = c;
            var text = S(e, "stdout");
            if (text.Length > 0) lines.AddRange(StripAnsi(text).Replace("\r\n", "\n").Split('\n'));
        }
        return (lines, last);
    }

    /// <summary>A workflow's nodes as status lines ("web-deploy: successful").</summary>
    public async Task<List<string>> WorkflowNodesAsync(int workflowJobId, CancellationToken ct)
    {
        var nodes = await ListAsync($"workflow_jobs/{workflowJobId}/workflow_nodes/", 500, ct);
        return nodes.Select(n =>
        {
            var sf = n["summary_fields"];
            var name = S(sf?["job"], "name") is { Length: > 0 } jn ? jn : S(sf?["unified_job_template"], "name") is { Length: > 0 } tn ? tn : "node " + S(n, "id");
            return $"{Clean(name, 120)}: {(S(sf?["job"], "status") is { Length: > 0 } st ? st : "not started")}";
        }).ToList();
    }

    /// <summary>The whole plain-text output of a job (capped by the client's answer size).</summary>
    public async Task<string> StdoutAsync(JobKind k, int id, CancellationToken ct)
    {
        NeedRoot();
        using var r = await _http.GetAsync($"{Root.TrimStart('/')}{Collection(k)}/{id}/stdout/?format=txt", ct);
        var text = await r.Content.ReadAsStringAsync(ct);
        Throw(r, text);
        return StripAnsi(text);
    }

    public Task CancelAsync(JobKind k, int id, CancellationToken ct) => PostAsync($"{Collection(k)}/{id}/cancel/", new JsonObject(), ct);

    // ---- helpers ------------------------------------------------------------------------------------------------------

    public static string S(JsonNode? o, string k) => o?[k] is JsonValue v ? v.ToString() : "";

    /// <summary>One line of display text from the API: control characters out, length capped.</summary>
    public static string Clean(string s, int max) { var t = new string(s.Where(ch => !char.IsControl(ch)).ToArray()); return t.Length > max ? t[..max] + "…" : t; }

    private static readonly Regex AnsiRx = new(@"\x1B\[[0-9;?]*[A-Za-z]|\x1B\][^\x07]*\x07");
    public static string StripAnsi(string s) => AnsiRx.Replace(s, "");

    private static JsonNode? Parse(string text)
    {
        if (text.Length == 0) return null;
        try { return JsonNode.Parse(text); } catch (System.Text.Json.JsonException) { return null; }
    }

    private static void Throw(HttpResponseMessage r, string text)
    {
        if (r.StatusCode == HttpStatusCode.Unauthorized) throw new UnauthorizedAccessException("the token was rejected (401): check it hasn't expired or been revoked");
        if (r.StatusCode == HttpStatusCode.Forbidden) throw new UnauthorizedAccessException("this token or user isn't allowed to do that (403)" + (Detail(text) is { Length: > 0 } d ? ": " + d : ""));
        if ((int)r.StatusCode is >= 300 and < 400) throw new InvalidOperationException($"HTTP {(int)r.StatusCode}: the server answered with a redirect, which isn't followed (check the address)");
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)r.StatusCode}: {(Detail(text) is { Length: > 0 } d2 ? d2 : r.ReasonPhrase ?? "")}");
    }

    /// <summary>AAP's error text ("detail", or the first field error), masked and one line.</summary>
    private static string Detail(string text)
    {
        if (Parse(text) is not JsonObject o) return "";
        var msg = S(o, "detail") is { Length: > 0 } d ? d
            : o.Select(kv => kv.Value is JsonArray a && a.Count > 0 ? $"{kv.Key}: {a[0]}" : kv.Value is JsonValue v ? $"{kv.Key}: {v}" : "").FirstOrDefault(x => x.Length > 0) ?? "";
        return Redaction.Mask(Clean(msg, 300));
    }

    public void Dispose() => _http.Dispose();
}
