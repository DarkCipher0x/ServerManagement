using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using DcxManager.Reports;
using DcxManager.Services;
using DcxManager.Views;

namespace DcxManager.Ai;

/// <summary>
/// Claude Code (Anthropic's agentic CLI) on this PC, driven by the configured AI engine:
/// <list type="bullet">
/// <item>Engine "Anthropic Messages API" at a non-local address (the Claude API): real Claude Code with Claude's models,
/// signed in the way Claude Code itself is signed in (its /login, or the user's own environment). The app's API key is
/// never handed to it: Claude Code runs shell commands, and anything in its environment is readable by them.</item>
/// <item>Any other engine (or the Anthropic engine pointed at a local Ollama): a LOCAL Ollama model as its brain. Ollama
/// 0.14+ speaks the Anthropic Messages API, so Claude Code is pointed at it with ANTHROPIC_BASE_URL and prompts and server
/// data stay on machines you control.</item>
/// </list>
/// The launcher used to be Ollama-only, so with the Claude API selected it failed with "Ollama isn't reachable".
/// </summary>
public static class ClaudeCode
{
    /// <param name="ClaudeApi">True = real Claude Code against the Claude API at <paramref name="ApiUrl"/>; false = Ollama.</param>
    public sealed record Status(string? ClaudePath, string? OllamaVersion, string OllamaUrl, bool OllamaNewEnough, string Model, string? Problem, bool ClaudeApi = false, string ApiUrl = "")
    {
        /// <summary>Where Claude Code's model requests go (checked against offline mode).</summary>
        public string Endpoint => ClaudeApi ? ApiUrl : OllamaUrl;
    }

    private const string DefaultApiUrl = "https://api.anthropic.com";

    private static string ApiUrl => AppSettings.Current.AnthropicUrl.Trim().TrimEnd('/') is { Length: > 0 } u ? u : DefaultApiUrl;

    /// <summary>True when Claude Code should run against the Claude API: AI is on and the engine is the Anthropic Messages
    /// API at an address that isn't local (a local one is Ollama's Anthropic-compatible endpoint).</summary>
    public static bool UsesClaudeApi => AppSettings.Current.AiEnabled && AppSettings.Current.AiEngine == "anthropic" && !AiClient.IsLocal(ApiUrl);

    /// <summary>A name Claude Code accepts for a Claude model: a full id (claude-…) or one of its aliases.</summary>
    internal static bool IsClaudeModel(string m) =>
        m.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(m, @"^(opus|sonnet|haiku|fable|opusplan|default)(\[1m\])?$", RegexOptions.IgnoreCase);

    public static string Workspace
    {
        get
        {
            var w = AppSettings.Current.ClaudeCodeWorkspace;
            // Documents is often redirected into OneDrive; the reports written here are plain Markdown, so stay local then.
            return w.Trim().Length > 0 ? w.Trim() : StorageGuard.LocalDefault(Environment.SpecialFolder.MyDocuments, Path.Combine(AppInfo.Company, "claude-workspace"), "claude-workspace");
        }
    }

    /// <summary>0.6.33: the default workspace is encrypted by Windows for this account (Claude Code reads it as this user);
    /// a folder chosen in Settings is left as it is.</summary>
    private static void PrepareWorkspace()
    {
        if (AppSettings.Current.ClaudeCodeWorkspace.Trim().Length == 0) PrivateFolders.Ensure(Workspace);
        else Directory.CreateDirectory(Workspace);
    }

    /// <summary>The model Claude Code is started with. Ollama: "Claude Code model", else the Ollama model. Claude API: "Claude
    /// Code model" when it names a Claude model, else empty = Claude Code's own default (an Ollama model name left in that
    /// box from local use would only make the Claude API refuse the session).</summary>
    public static string Model
    {
        get
        {
            var cc = AppSettings.Current.ClaudeCodeModel.Trim();
            if (UsesClaudeApi) return IsClaudeModel(cc) ? cc : "";
            return cc.Length > 0 ? cc : AppSettings.Current.OllamaModel;
        }
    }

    /// <summary>For dialogs and the status line, e.g. "Claude API, Claude Code's default model" or "local model qwen3-coder:30b".</summary>
    public static string Describe(string model, bool claudeApi) => claudeApi
        ? "Claude API, " + (model.Length > 0 ? model : "Claude Code's default model")
        : "local model " + model;

    private static readonly object SharedLock = new();
    private static Task<Status>? _shared;
    private static CancellationTokenSource? _sharedCts;
    private static int _waiters, _calls, _started;

    /// <summary>Self-test: shared-check bookkeeping.</summary>
    internal static string SharedStateForTest { get { lock (SharedLock) return $"{_calls} shared calls, {_started} checks started, {_waiters} waiting, in flight: {_shared is { IsCompleted: false }}"; } }

    /// <summary>
    /// DetectAsync for Settings: a caller that arrives while a check is running joins it instead of starting another, and
    /// the check is cancelled once every screen waiting for it has closed. Null = <paramref name="closed"/> fired first.
    /// A hung Ollama (accepts, never answers) made every Settings open wait out its own 4 s check; quick reopens stacked
    /// them up and grew the thread pool (s36c, the endurance flake). Now it costs at most one waiting request.
    /// </summary>
    public static async Task<Status?> SharedDetectAsync(CancellationToken closed)
    {
        Task<Status> t;
        lock (SharedLock)
        {
            _calls++;
            if (_shared is not { IsCompleted: false })
            {
                _started++;
                _sharedCts = new CancellationTokenSource();
                _shared = DetectAsync(_sharedCts.Token);
            }
            t = _shared;
            _waiters++;
        }
        try { return await t.WaitAsync(closed); }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { return null; }
        finally
        {
            lock (SharedLock) { if (--_waiters == 0 && _shared == t && !t.IsCompleted) { _sharedCts!.Cancel(); _shared = null; } }
        }
    }

    public static async Task<Status> DetectAsync(CancellationToken ct = default)
    {
        string? path = null;
        var (code, output) = await AiClient.RunLocalAsync("where.exe", "claude", TimeSpan.FromSeconds(5), ct);
        if (code == 0) path = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (path == null)
        {
            var native = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
            if (File.Exists(native)) path = native;
        }
        string? off = !AiClient.FeatureOn(AiFeature.ClaudeCode) || !AppSettings.Current.AiEnabled ? "Claude Code integration is switched off in Settings → AI engine." : null;
        if (UsesClaudeApi)
        {
            // Real Claude Code: nothing local to probe; Claude Code signs in by itself on first start if it needs to.
            // The same opt-in (and policy) as every other internet AI call (AiClient, AiWorkspace).
            string? why = path == null ? "Claude Code isn't installed. Install it (PowerShell): irm https://claude.ai/install.ps1 | iex"
                : off ?? (!IsHttps(ApiUrl) ? $"The Anthropic address in Settings → AI engine ({ApiUrl}) isn't an https:// address. Claude Code would send its own sign-in there, so it isn't started."
                : !AppSettings.Current.AiAllowCloud ? $"{ApiUrl} is not a local/LAN address and internet AI providers are not allowed (Settings → AI engine)." : null);
            return new Status(path, null, "", false, Model, why, ClaudeApi: true, ApiUrl: ApiUrl);
        }
        string url = "http://localhost:11434"; string? ver = null; bool ok = false;
        try
        {
            url = await OllamaClient.BaseUrlAsync();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(4000);
            ver = await OllamaClient.VersionAsync(cts.Token);
            ok = Version.TryParse(Regex.Match(ver, @"^\d+\.\d+(\.\d+)?").Value, out var v) && v >= new Version(0, 14);
        }
        catch { }
        string? problem = path == null ? "Claude Code isn't installed. Install it (PowerShell): irm https://claude.ai/install.ps1 | iex"
            : ver == null ? $"Ollama isn't reachable at {url}. Start Ollama (or set its address / SSH tunnel in Settings)."
            : !ok ? $"Ollama {ver} is too old — Claude Code needs Ollama 0.14 or newer (Anthropic-compatible API). Update Ollama."
            : off;
        return new Status(path, ver, url, ok, Model, problem);
    }

    /// <summary>Opens Claude Code in a console window in the workspace, wired to the configured engine (Claude API or local Ollama).</summary>
    public static async Task LaunchAsync(string? prompt = null)
    {
        var st = await DetectAsync();
        if (st.Problem != null) { Ui.Dialogs.Error("Claude Code", st.Problem); return; }
        // Offline mode (ADR-016): only with an allowed model endpoint (the CLI also runs with its non-essential traffic off).
        try { await Offline.EnforceAsync(st.Endpoint, "Claude Code (model endpoint)"); }
        catch (OfflineBlockedException ex) { Offline.Tell(ex); return; }
        PrepareWorkspace();
        Directory.CreateDirectory(Path.Combine(Workspace, "reports"));
        var guide = Path.Combine(Workspace, "CLAUDE.md");
        // A guide an earlier version wrote (it said "local model through Ollama") is replaced; one the user edited is kept.
        if (!File.Exists(guide) || Norm(File.ReadAllText(guide)) == Norm(OldGuide)) File.WriteAllText(guide, Guide, new UTF8Encoding(false));

        if (st.Model.Length > 0 && !Regex.IsMatch(st.Model, ModelRx)) { Ui.Dialogs.Error("Claude Code", $"The model name “{st.Model}” has characters that can't go on a command line. Change it in Settings → AI engine."); return; }
        if (CmdArguments(st.ClaudePath!, st.Model, prompt) is not { } args) { Ui.Dialogs.Error("Claude Code", $"Claude Code's path “{st.ClaudePath}” has characters that can't go on a command line."); return; }
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), args) { UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = Workspace };
        var env = psi.Environment;
        if (st.ClaudeApi)
        {
            // Real Claude Code. Its sign-in is its own (its /login, or the user's own ANTHROPIC_API_KEY); the app's key is
            // deliberately not passed (see the class summary). An inherited ANTHROPIC_BASE_URL that points at a local server
            // would send it straight back to Ollama, so that pair is dropped; a gateway configured in Settings is passed on.
            if (env.TryGetValue("ANTHROPIC_BASE_URL", out var inherited) && inherited is { Length: > 0 } && AiClient.IsLocal(inherited))
            {
                env.Remove("ANTHROPIC_BASE_URL");
                env.Remove("ANTHROPIC_AUTH_TOKEN");
            }
            if (!string.Equals(st.ApiUrl, DefaultApiUrl, StringComparison.OrdinalIgnoreCase)) env["ANTHROPIC_BASE_URL"] = st.ApiUrl;
        }
        else
        {
            env["ANTHROPIC_BASE_URL"] = st.OllamaUrl;
            env["ANTHROPIC_AUTH_TOKEN"] = "ollama";
            env["ANTHROPIC_API_KEY"] = "";
            foreach (var k in new[] { "ANTHROPIC_MODEL", "ANTHROPIC_SMALL_FAST_MODEL", "ANTHROPIC_DEFAULT_HAIKU_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL" }) env[k] = st.Model;
        }
        env["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
        env["DISABLE_TELEMETRY"] = "1";
        try
        {
            Process.Start(psi);
            AuditLog.Write("you", "claude-code", "launched with " + Describe(st.Model, st.ClaudeApi), st.Endpoint);
            Ui.Window.Status($"Claude Code started in {Workspace} using {Describe(st.Model, st.ClaudeApi)} via {st.Endpoint}");
        }
        catch (Exception ex) { Ui.Dialogs.Error("Claude Code", ex.Message); }
    }

    private const string ModelRx = @"^[A-Za-z0-9._:/\[\]@-]{1,120}$";

    /// <summary>A custom Anthropic address gets Claude Code's own sign-in, so it must be https (2026-11-28 review).</summary>
    internal static bool IsHttps(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host.Length > 0;

    /// <summary>cmd.exe's arguments: /s /k "the whole command". cmd reads the line itself, so .NET's argument quoting
    /// doesn't stop '&amp;', and with more than two quotes cmd strips the first and last one, which broke a claude.exe path
    /// with spaces (2026-11-28 review); /s strips exactly the outer pair. Null when the path can't go on a command line.</summary>
    internal static string? CmdArguments(string claudePath, string model, string? prompt)
    {
        if (claudePath.Length == 0 || claudePath.IndexOfAny(new[] { '"', '%', '!', '\r', '\n' }) >= 0) return null;
        if (model.Length > 0 && !Regex.IsMatch(model, ModelRx)) return null;
        var sb = new StringBuilder("/d /s /k \"\"").Append(claudePath).Append('"');
        if (model.Length > 0) sb.Append(" --model ").Append(model);
        if (!string.IsNullOrWhiteSpace(prompt)) sb.Append(" \"").Append(Regex.Replace(prompt, @"[""&|<>^%!\r\n]", " ")).Append('"');
        return sb.Append('"').ToString();
    }

    private static string Norm(string s) => s.Replace("\r\n", "\n").Trim();

    /// <summary>Writes the report into the workspace (after consent — it becomes a plain file) and opens Claude Code on it.</summary>
    public static void OpenWithReport(ServerReport r)
    {
        bool api = UsesClaudeApi;
        if (!Ui.Dialogs.Confirm("Open in Claude Code", $"Write this report as a plain Markdown file into\n{Path.Combine(Workspace, "reports")}\nand open Claude Code ({Describe(Model, api)}) to work through it?\n\n{(api ? "Claude Code sends what it reads to Anthropic's Claude API. " : "")}{(AppSettings.Current.ClaudeCodeWorkspace.Trim().Length == 0 && PrivateFolders.Unavailable == null ? "The file is encrypted by Windows for your account (Claude Code reads it as you), not with the app's key." : "The file isn't encrypted.")} Secrets in evidence are masked{(AppSettings.Current.AiRedactSecrets ? "" : " — masking is OFF in Settings")}.", "Open")) return;
        PrepareWorkspace();
        Directory.CreateDirectory(Path.Combine(Workspace, "reports"));
        var name = $"report-{r.Created:yyyyMMdd-HHmm}-{string.Concat(r.Hosts.FirstOrDefault()?.Where(char.IsLetterOrDigit) ?? "fleet")}.md";
        var md = ReportEngine.Markdown(r);
        if (AppSettings.Current.AiRedactSecrets) md = AiClient.Redact(md);
        File.WriteAllText(Path.Combine(Workspace, "reports", name), md, new UTF8Encoding(false));
        _ = LaunchAsync($"Read reports/{name} and help me work through the findings most important first. Explain the commands before I run anything.");
    }

    private const string Guide = """
        # Workspace for DarkCipher ServerManagement

        You are helping an experienced Linux / infrastructure engineer. This folder holds reports and notes exported from
        DarkCipher ServerManagement (reports/). The engineer runs changes themselves — explain commands and their impact,
        prefer read-only diagnostics first, and never ask for or print secrets (private keys, passwords, API tokens).
        Keep answers focused and verify claims against the files.
        """;

    /// <summary>The guide written before the launcher followed the engine; replaced when found unchanged.</summary>
    private const string OldGuide = """
        # Workspace for DarkCipher ServerManagement

        You are helping an experienced Linux / infrastructure engineer. This folder holds reports and notes exported from
        DarkCipher ServerManagement (reports/). The engineer runs changes themselves — explain commands and their impact,
        prefer read-only diagnostics first, and never ask for or print secrets (private keys, passwords, API tokens).
        You are running on a local open-weight model through Ollama, so keep answers focused and verify claims against the files.
        """;
}
