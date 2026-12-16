using System.Windows;
using System.Windows.Controls;
using DcxManager.Ansible;
using DcxManager.Infra;
using DcxManager.Infra.Aap;
using DcxManager.Services;
using DcxManager.Sessions;

namespace DcxManager.Views;

/// <summary>
/// Ansible (0.3.0 §16): a control node (a WSL distribution on this PC, or a saved Linux host), an inventory generated
/// from the saved hosts you tick, and the everyday commands — ping, facts, ad-hoc modules, playbooks (check / diff /
/// limit / tags / extra vars / become), ansible-lint, ansible-vault, ansible-galaxy, the inventory graph, ansible-doc,
/// ansible-config and the version check. Output streams in, masked. Anything that changes servers asks first (PRODUCTION
/// hosts in the run mean typing PRODUCTION); vault and become passwords go to the control node on stdin only.
/// <para>0.6.55 (ADR-125): the Automation Platform panel launches job templates and workflows of a saved Red Hat Ansible
/// Automation Platform / AWX connection (Infrastructure → Add → Automation) through its API: limit, check mode and extra vars
/// when the template prompts for them, its survey and launch-time passwords asked here (never stored), output streamed from
/// the job's events; Stop cancels the job in AAP.</para>
/// </summary>
public sealed class AnsibleView : UserControl, IDisposable
{
    private readonly ComboBox _node = new() { Width = 260, ToolTip = "Where ansible runs: a WSL distribution on this PC or a saved Linux host with Ansible installed" };
    private readonly ListBox _hosts = new() { Height = 150, SelectionMode = SelectionMode.Multiple };
    private readonly TextBox _pattern = Box(160, "all", "Host pattern: all, a group (env_production, folder_lab), a name, web*:!db");
    private readonly TextBox _module = Box(170, "ping", "Module for an ad-hoc run, e.g. ping, setup, shell, ansible.builtin.copy");
    private readonly TextBox _args = Box(260, "", "Module arguments, e.g. uptime  or  src=/etc/hosts dest=/tmp/hosts");
    private readonly TextBox _playbook = Box(280, "~/playbooks/site.yml", "Path on the control node");
    private readonly TextBox _limit = Box(120, "", "--limit");
    private readonly TextBox _tags = Box(120, "", "--tags");
    private readonly TextBox _extra = Box(200, "", "--extra-vars, e.g. version=1.2 or a JSON object");
    private readonly TextBox _skipTags = Box(110, "", "--skip-tags");
    private readonly TextBox _startAt = Box(170, "", "--start-at-task: the task name to begin at");
    private readonly TextBox _forks = Box(50, "", "--forks: parallel hosts (empty = Ansible's default, 5)");
    private readonly CheckBox _check = new() { Content = "--check", IsChecked = true, ToolTip = "Dry run: report what would change" };
    private readonly CheckBox _diff = new() { Content = "--diff", IsChecked = true };
    private readonly CheckBox _become = new() { Content = "become (sudo)", ToolTip = "Asks for the become password at run time (sent on stdin, never stored)" };
    private readonly CheckBox _vault = new() { Content = "vault password", ToolTip = "Asks for the vault password at run time (sent on stdin, never stored)" };
    private readonly ComboBox _verbosity = new() { Width = 70 };
    private readonly TextBox _file = Box(280, "", "File on the control node (a vault file, requirements.yml)");
    private readonly ComboBox _vaultOp = new() { Width = 110 };
    private readonly TextBox _doc = Box(170, "ansible.builtin.copy", "Module to document");
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6) };
    private readonly TextBox _out = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
    private CancellationTokenSource? _cts;
    // ---- Automation Platform (0.6.55) ----
    private readonly ComboBox _aapConn = new() { Width = 260, ToolTip = "A saved Automation Platform / AWX connection (Infrastructure → Add → Automation)" };
    private readonly ComboBox _aapTemplate = new() { Width = 320, ToolTip = "Job templates and workflows this token can see (↻ to load)" };
    private readonly TextBox _aapLimit = Box(140, "", "Limit (host pattern), only when the template prompts for it on launch");
    private readonly TextBox _aapVars = Box(240, "", "Extra variables as a JSON object, e.g. {\"version\": \"1.2\"}, only when the template prompts for them");
    private readonly CheckBox _aapCheck = new() { Content = "check mode", ToolTip = "Ansible's dry run (job type check), only when the template prompts for the job type" };
    private readonly TextBlock _aapHint = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
    private (AapClient.JobKind Kind, int Id)? _aapRunning;
    private readonly List<Button> _buttons = new();

    /// <summary>The self-test replaces the runner so nothing real runs.</summary>
    internal Func<IAnsibleRunner?>? RunnerForTest { get; set; }
    internal Func<string, string?>? PromptForTest { get; set; }
    /// <summary>The self-test answers the PRODUCTION confirmation here instead of reaching a dialog.</summary>
    internal Func<IReadOnlyCollection<HostEntry>, bool>? ConfirmForTest { get; set; }

    private List<string> _wsl = new();

    /// <summary>The saved Automation Platform connections; keeps the current pick.</summary>
    private void FillAap()
    {
        var was = (_aapConn.SelectedItem as ComboBoxItem)?.Tag as ProviderConfig;
        _aapConn.Items.Clear();
        foreach (var c in AppData.Current.InfraProviders.Where(c => c.Kind == "aap").OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            _aapConn.Items.Add(new ComboBoxItem { Content = $"{c.Name}  ·  {c.Environment}", Tag = c });
        _aapConn.SelectedItem = _aapConn.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag == was) ?? (_aapConn.Items.Count > 0 ? _aapConn.Items[0] : null);
        _aapHint.Text = _aapConn.Items.Count == 0
            ? "No Automation Platform connection yet: add one under Infrastructure → ＋ Add → Automation (an API token in the vault), then come back here."
            : "Launches run in Automation Platform with the template's own inventory and credentials. Survey answers and passwords are asked at launch and never stored; extra vars are not written to the audit log.";
    }

    /// <summary>The control nodes: WSL distributions (read once) and the saved Linux SSH hosts; keeps the current pick.</summary>
    private void FillNodes()
    {
        var was = (_node.SelectedItem as ComboBoxItem)?.Content as string;
        _node.Items.Clear();
        foreach (var d in _wsl) _node.Items.Add(new ComboBoxItem { Content = $"WSL · {d}", Tag = new WslAnsibleRunner(d) });
        foreach (var h in AppData.Current.Hosts.Where(h => h.Protocol == "ssh" && !h.IsAdHoc && h.Platform != "windows").OrderBy(h => h.Display, StringComparer.OrdinalIgnoreCase))
            _node.Items.Add(new ComboBoxItem { Content = "host · " + h.Display, Tag = new SshAnsibleRunner(h) });
        _node.SelectedItem = _node.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Content == was) ?? (_node.Items.Count > 0 ? _node.Items[0] : null);
    }

    /// <summary>The inventory list; a host keeps its tick across a refresh, a new host starts ticked.</summary>
    private void FillHosts()
    {
        var known = _hosts.Items.OfType<ListBoxItem>().ToDictionary(i => ((HostEntry)i.Tag).Id, i => i.IsSelected);
        _hosts.Items.Clear();
        foreach (var h in AppData.Current.Hosts.Where(h => h.Protocol == "ssh" && !h.IsAdHoc && h.Address.Length > 0).OrderBy(h => h.Group).ThenBy(h => h.Display, StringComparer.OrdinalIgnoreCase))
            _hosts.Items.Add(new ListBoxItem { Content = $"{h.Group} / {h.Display}  ·  {h.Username}:{h.Port}" + (Envs.IsProduction(h.Environment) ? "  ⚠ PRODUCTION" : ""), Tag = h, IsSelected = known.TryGetValue(h.Id, out var on) ? on : true });
    }

    public AnsibleView()
    {
        var root = new DockPanel { Margin = new Thickness(14, 12, 14, 12) };
        var head = new StackPanel();
        head.Children.Add(new TextBlock { Text = "Ansible", Style = (Style)FindResource("H1") });
        head.Children.Add(new TextBlock { Text = "Runs on a control node (Ansible doesn't run on Windows): a WSL distribution here, or a saved Linux host. The inventory is generated from the hosts you tick and written to a private temp folder on the node for the run only. Passwords travel on stdin, never on a command line or disk.", Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 4, 0, 8), TextWrapping = TextWrapping.Wrap });
        _wsl = LocalShells.WslDistributions().Select(d => d.Name).ToList();
        FillNodes();
        foreach (var v in new[] { "quiet", "-v", "-vv", "-vvv" }) _verbosity.Items.Add(v);
        _verbosity.SelectedIndex = 0;
        foreach (var op in new[] { "view", "encrypt", "decrypt", "rekey", "edit-check" }) _vaultOp.Items.Add(op);
        _vaultOp.SelectedIndex = 0;
        var stop = Btn("■ Stop"); stop.Click += (_, _) => _cts?.Cancel();
        head.Children.Add(Bar(Label("control node"), _node, Run("ⓘ Version", () => Go("Version", AnsibleCommands.Version(), false, inventory: false)), stop));

        FillHosts();
        // 0.5.0: hosts added, renamed or removed elsewhere show here at once (ticks and the chosen node are kept).
        Live.While(this, h => AppData.Changed += h, h => AppData.Changed -= h, () => { FillNodes(); FillHosts(); FillAap(); });
        var invHead = new WrapPanel();
        invHead.Children.Add(Label("inventory hosts (select)"));
        invHead.Children.Add(Run("☷ Preview inventory", () => { _out.Text = Inventory().Yaml; _status.Text = $"{Inventory().Entries.Count} host(s) in the inventory."; return Task.CompletedTask; }));
        invHead.Children.Add(Run("⌗ Graph", () => Go("Inventory graph", AnsibleCommands.Graph(), false)));
        head.Children.Add(invHead);
        head.Children.Add(_hosts);

        head.Children.Add(Bar(Label("pattern"), _pattern, Run("◉ Ping", () => Go("Ping", AnsibleCommands.Ping(_pattern.Text), false), primary: true),
            Run("☰ Facts", () => Go("Facts", AnsibleCommands.Facts(_pattern.Text, ""), false)),
            Label("module"), _module, Label("args"), _args, _become, Run("▶ Ad-hoc", () => Go("Ad-hoc " + _module.Text.Trim(), AnsibleCommands.AdHoc(_pattern.Text, _module.Text, _args.Text, _become.IsChecked == true), changes: !ReadOnlyModule(_module.Text)))));
        head.Children.Add(Bar(Label("playbook"), _playbook, _check, _diff, Label("limit"), _limit, Label("tags"), _tags, Label("skip tags"), _skipTags, Label("extra vars"), _extra,
            Label("start at task"), _startAt, Label("forks"), _forks, _vault, _verbosity));
        head.Children.Add(Bar(
            Run("▶ Run playbook", () => Go("Playbook " + _playbook.Text.Trim(), AnsibleCommands.Playbook(_playbook.Text, PlaybookOptions(), _vault.IsChecked == true), changes: _check.IsChecked != true), primary: true),
            Run("✓ Syntax check", () => Go("Syntax check", AnsibleCommands.SyntaxCheck(_playbook.Text), false), tip: "Parses the playbook and what it includes on the control node; runs nothing"),
            Run("☰ List tasks", () => Go("List tasks", AnsibleCommands.ListTasks(_playbook.Text, _limit.Text, _tags.Text), false), tip: "The tasks the playbook would run (limit and tags respected), without running them"),
            Run("⌂ List hosts", () => Go("List hosts", AnsibleCommands.ListHosts(_playbook.Text, _limit.Text), false), tip: "Which inventory hosts each play would touch"),
            Run("✓ Lint", () => Go("Lint", AnsibleCommands.Lint(_playbook.Text), false, inventory: false))));
        head.Children.Add(Bar(Label("file"), _file, Label("vault"), _vaultOp, Run("⚿ Vault", VaultAsync),
            Run("⇩ Galaxy roles -r", () => Go("Galaxy roles", AnsibleCommands.Galaxy(_file.Text), changes: true, inventory: false, nodeChange: true), tip: "ansible-galaxy install -r <file> (roles)"),
            Run("⇩ Galaxy collections -r", () => Go("Galaxy collections", AnsibleCommands.CollectionInstall(_file.Text), changes: true, inventory: false, nodeChange: true), tip: "ansible-galaxy collection install -r <file>"),
            Run("☷ Installed", () => Go("Installed collections and roles", AnsibleCommands.Installed(), false, inventory: false)),
            Label("doc"), _doc, Run("? Doc", () => Go("Doc", AnsibleCommands.Doc(_doc.Text), false, inventory: false)), Run("⚙ Config", () => Go("Config", AnsibleCommands.Config(), false, inventory: false))));
        // 0.6.55: Red Hat Ansible Automation Platform / AWX through its API.
        FillAap();
        _aapHint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var aap = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
        aap.Children.Add(_aapHint);
        aap.Children.Add(Bar(Label("connection"), _aapConn, Run("↻ Templates", AapLoadAsync, tip: "Loads the job templates and workflows this token can see")));
        aap.Children.Add(Bar(Label("template"), _aapTemplate, Label("limit"), _aapLimit, _aapCheck, Label("extra vars"), _aapVars,
            Run("▶ Launch", AapLaunchAsync, primary: true, tip: "Asks for the survey and any launch-time passwords, confirms, launches and streams the job's output; ■ Stop cancels the job in AAP"),
            Run("☷ Recent jobs", AapRecentAsync, tip: "The last 25 jobs on this connection")));
        head.Children.Add(new Expander { Header = "Red Hat Ansible Automation Platform (API)", Content = aap, IsExpanded = AppData.Current.InfraProviders.Any(c => c.Kind == "aap"), Margin = new Thickness(0, 2, 0, 6) });
        // The output: copy, save, or keep it with an incident (the full text, masked as shown).
        var outBar = new WrapPanel();
        outBar.Children.Add(Label("output"));
        var copy = Btn("⧉ Copy"); copy.Click += (_, _) => Menus.Clip(_out.Text); outBar.Children.Add(copy);
        var save = Btn("⤓ Save…"); save.Click += (_, _) => Menus.SaveText(_out.Text, $"ansible-{DateTime.Now:yyyyMMdd-HHmm}.log", "Log|*.log;*.txt|All files|*.*"); outBar.Children.Add(save);
        var inc = Btn("⚑ Add to incident"); inc.ToolTip = "Keeps this run's output on the active incident's timeline (encrypted)";
        inc.Click += (_, _) => { if (_out.Text.Trim().Length > 0) IncidentUi.AddText(Incidents.ItemKind.Log, _out.Text.Split('\n')[0].TrimStart('$', ' '), _out.Text); };
        outBar.Children.Add(inc);
        head.Children.Add(outBar);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        head.Children.Add(_status);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);
        _out.Mono();
        root.Children.Add(_out);
        Content = root;
    }

    private static TextBox Box(double w, string text, string tip) => new() { Width = w, Padding = new Thickness(5, 4, 5, 4), Text = text, ToolTip = tip };
    private static TextBlock Label(string t) => new() { Text = t, Style = (Style)Application.Current.Resources["Label"], VerticalAlignment = VerticalAlignment.Center };
    private static WrapPanel Bar(params UIElement[] items) { var w = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) }; foreach (var i in items) { if (i is FrameworkElement f) { f.Margin = new Thickness(0, 0, 8, 4); f.VerticalAlignment = VerticalAlignment.Center; } w.Children.Add(i); } return w; }
    private static Button Btn(string t) => new() { Content = t, Margin = new Thickness(0, 0, 6, 4) };
    private AnsibleCommands.PlaybookOptions PlaybookOptions() => new(_check.IsChecked == true, _diff.IsChecked == true, _limit.Text, _tags.Text, _extra.Text, _become.IsChecked == true, _verbosity.SelectedIndex,
        int.TryParse(_forks.Text.Trim(), out var f) ? f : 0, _startAt.Text, _skipTags.Text);

    private Button Run(string t, Func<Task> a, bool primary = false, string? tip = null)
    {
        var b = Btn(t);
        b.ToolTip = tip;
        if (primary) b.Style = (Style)FindResource("PrimaryButton");
        b.Click += async (_, _) =>
        {
            foreach (var x in _buttons) x.IsEnabled = false;
            try { await a(); }
            catch (OperationCanceledException) { _status.Text = "Stopped."; }
            catch (Exception ex) { _status.Text = "✕ " + ex.Message; }
            finally { foreach (var x in _buttons) x.IsEnabled = true; }
        };
        _buttons.Add(b);
        return b;
    }

    private static bool ReadOnlyModule(string m) => m.Trim().ToLowerInvariant() is "ping" or "setup" or "gather_facts" or "ansible.builtin.ping" or "ansible.builtin.setup" or "debug" or "ansible.builtin.debug" or "stat" or "ansible.builtin.stat";

    private IAnsibleRunner Runner => RunnerForTest?.Invoke() ?? (_node.SelectedItem as ComboBoxItem)?.Tag as IAnsibleRunner ?? throw new InvalidOperationException("Pick a control node: a WSL distribution (install one with wsl --install) or a saved Linux host.");
    private List<HostEntry> Selected => _hosts.SelectedItems.OfType<ListBoxItem>().Select(i => (HostEntry)i.Tag).ToList();
    public AnsibleInventory.Inventory Inventory() => AnsibleInventory.Build(Selected);
    private string? Ask(string what) => PromptForTest != null ? PromptForTest(what) : Dialogs.Prompt("Ansible", what, password: true);

    private Task VaultAsync()
    {
        var op = _vaultOp.SelectedItem as string ?? "view";
        return Go("Vault " + op, AnsibleCommands.Vault(op, _file.Text), changes: op is "encrypt" or "decrypt" or "rekey", inventory: false, nodeChange: op is "encrypt" or "decrypt" or "rekey", needVault: true, needSecond: op == "rekey" ? "New vault password:" : null);
    }

    /// <summary>Builds the job (inventory, passwords on stdin), confirms when it changes anything, runs it and streams the output.</summary>
    private async Task Go(string title, string command, bool changes, bool inventory = true, bool nodeChange = false, bool needVault = false, string? needSecond = null)
    {
        var runner = Runner;
        var inv = inventory ? Inventory() : new AnsibleInventory.Inventory("", new());
        if (inventory && inv.Entries.Count == 0) throw new InvalidOperationException("Select at least one host for the inventory.");
        if (changes && inventory)
        {
            var hosts = inv.Entries.Select(e => e.Host).ToList();
            if (!(ConfirmForTest?.Invoke(hosts) ?? Envs.ConfirmMany(hosts, "Ansible", $"{title} will run against these hosts and may change them:", "Run"))) return;
        }
        if (nodeChange && runner is SshAnsibleRunner s && !Envs.Confirm(s.Host, "Ansible", $"{title} changes files on the control node {s.Name}.", "Run", danger: false)) return;
        var vaultPw = ""; var becomePw = "";
        if (needVault || command.Contains("\"$d/vp.sh\"")) vaultPw = Ask("Vault password:") ?? throw new OperationCanceledException();
        if (command.Contains("\"$d/bp.sh\"")) becomePw = Ask(needSecond ?? "Become (sudo) password:") ?? throw new OperationCanceledException();
        var job = AnsibleCommands.Make(title, command, inv.Yaml, vaultPw, becomePw, changes);
        _cts?.Cancel(); _cts = new CancellationTokenSource();
        _out.Text = $"$ {title}  —  on {runner.Name}\n";
        _status.Text = $"{title} is running on {runner.Name}…";
        AuditLog.Write("you", "ansible", title, $"{runner.Name}; {inv.Entries.Count} host(s)");
        var code = await runner.RunAsync(job, line => { if (Dispatcher.CheckAccess()) Append(Redaction.Mask(line)); else Dispatcher.BeginInvoke(() => Append(Redaction.Mask(line))); }, _cts.Token);
        _status.Text = code == 0 ? $"{title}: done." : code == 127 ? $"{title}: Ansible isn't installed on {runner.Name}." : $"{title}: exit code {code} — see the output.";
        AuditLog.Write("you", "ansible", title + " finished", $"exit {code}");
    }

    private void Append(string s)
    {
        _out.AppendText(s + "\n");
        if (_out.Text.Length > 400_000) _out.Text = _out.Text[^300_000..];
        _out.ScrollToEnd();
    }

    // ---- Automation Platform (0.6.55, ADR-125) -------------------------------------------------------------------------

    /// <summary>The self-test builds the provider over a fake API here.</summary>
    internal Func<ProviderConfig, AapProvider>? AapProviderForTest { get; set; }
    internal TimeSpan AapPollEvery { get; set; } = TimeSpan.FromSeconds(2);
    private readonly Dictionary<string, AapProvider> _aapProviders = new();

    private sealed record AapTemplate(int Id, string Name, bool Workflow, bool Survey)
    {
        public override string ToString() => (Workflow ? "⇶ " : "▶ ") + Name + (Survey ? "  (survey)" : "");
    }

    /// <summary>The chosen connection's provider (one per connection and trust setting, so its API is found once), after the
    /// lock and read-only checks the Infrastructure screen makes.</summary>
    private AapProvider AapSelected(bool launching)
    {
        if ((_aapConn.SelectedItem as ComboBoxItem)?.Tag is not ProviderConfig c) throw new InvalidOperationException("Add an Automation Platform connection under Infrastructure → ＋ Add → Automation first.");
        if (Locks.IsLocked("infra:" + c.Id) && !Locks.IsOpen("infra:" + c.Id)) throw new InvalidOperationException($"“{c.Name}” is locked: unlock it on the Infrastructure screen.");
        if (launching && !c.AllowChanges) throw new InvalidOperationException($"“{c.Name}” is read-only: turn on “Allow changes” for it on the Infrastructure screen first.");
        var key = $"{c.Id}|{c.Endpoint}|{c.CredentialId}|{c.TlsSha256}|{TlsPinKey(c.TlsCaPem)}";
        if (!_aapProviders.TryGetValue(key, out var p)) _aapProviders[key] = p = AapProviderForTest?.Invoke(c) ?? new AapProvider(c);
        return p;
    }

    private static string TlsPinKey(string pem) => pem.Length == 0 ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(pem)))[..16];

    private static async Task<AapClient> AapClientAsync(AapProvider p, CancellationToken ct)
    {
        try { return await p.ClientAsync(ct); }
        catch (System.Net.Http.HttpRequestException) when (p.LastTls != TlsDecision.Accept)
        { throw new InvalidOperationException("The certificate isn't trusted: use Test connection on the Infrastructure screen to trust it or its CA."); }
    }

    private async Task AapLoadAsync()
    {
        var p = AapSelected(false);
        var api = await AapClientAsync(p, CancellationToken.None);
        var items = new List<AapTemplate>();
        foreach (var t in await api.ListAsync("job_templates/?order_by=name", 2000, CancellationToken.None))
            items.Add(new AapTemplate(AapClient.Id(AapClient.S(t, "id")), AapClient.Clean(AapClient.S(t, "name"), 200), false, AapClient.S(t, "survey_enabled") == "true"));
        foreach (var t in await api.ListAsync("workflow_job_templates/?order_by=name", 1000, CancellationToken.None))
            items.Add(new AapTemplate(AapClient.Id(AapClient.S(t, "id")), AapClient.Clean(AapClient.S(t, "name"), 200), true, AapClient.S(t, "survey_enabled") == "true"));
        var was = (_aapTemplate.SelectedItem as AapTemplate)?.Id;
        _aapTemplate.ItemsSource = items;
        _aapTemplate.SelectedItem = items.FirstOrDefault(i => i.Id == was) ?? items.FirstOrDefault();
        _status.Text = $"{items.Count} template(s) on {p.Config.Name} ({(api.Gateway ? "AAP 2.5+ gateway" : "controller / AWX")} {api.Version}).";
    }

    private async Task AapRecentAsync()
    {
        var p = AapSelected(false);
        var api = await AapClientAsync(p, CancellationToken.None);
        var jobs = await api.ListAsync("unified_jobs/?order_by=-id", 25, CancellationToken.None);
        _out.Text = $"$ recent jobs  —  on {p.Config.Name}\n" + string.Join("\n", jobs.Select(j =>
            $"{AapClient.S(j, "id"),7}  {AapClient.S(j, "status"),-11} {AapClient.S(j, "type"),-15} {AapClient.Clean(AapClient.S(j, "name"), 80)}  {AapClient.S(j, "started")}"));
        _status.Text = $"{jobs.Count} recent job(s) on {p.Config.Name}.";
    }

    /// <summary>A plain survey answer (test hook: <see cref="PromptForTest"/>).</summary>
    private string? AskText(string what, string initial) => PromptForTest != null ? PromptForTest(what) : Dialogs.Prompt("Automation Platform", what, initial);

    /// <summary>Survey, passwords, confirmation, launch, then the job's output until it ends (or Stop cancels it in AAP).</summary>
    private async Task AapLaunchAsync()
    {
        var p = AapSelected(true);
        if (_aapTemplate.SelectedItem is not AapTemplate t) throw new InvalidOperationException("Load the templates (↻ Templates) and pick one.");
        var api = await AapClientAsync(p, CancellationToken.None);
        var info = await api.LaunchInfoAsync(t.Id, t.Workflow, CancellationToken.None);
        var answers = new Dictionary<string, string>();
        foreach (var q in info.Survey)
        {
            var label = q.Question + (q.Required ? "" : " (optional)") + (q.Choices.Count > 0 ? $"\nOne of: {string.Join(", ", q.Choices)}" : "") + (q.Secret && q.HasStoredSecret ? "\nLeave empty to use the value saved in AAP." : "");
            var a = q.Secret ? Ask(label) : AskText(label, q.Default);
            if (a == null) return;
            answers[q.Variable] = a;
        }
        var passwords = new Dictionary<string, string>();
        foreach (var name in info.PasswordsNeeded)
        {
            var a = Ask($"The template's credential needs “{name}” at launch:");
            if (a == null) return;
            passwords[name] = a;
        }
        // Refuses what the template doesn't prompt for, before anything runs.
        var body = AapClient.LaunchBody(info, new AapClient.Launch(_aapLimit.Text, _aapCheck.IsChecked == true, _aapVars.Text, answers, passwords), t.Workflow);
        var c = p.Config;
        bool check = body.ContainsKey("job_type");
        bool strict = Envs.IsProduction(c.Environment) && !check;
        var confirm = $"Template:     {t.Name}{(t.Workflow ? " (workflow)" : "")}\nConnection:   {c.Name} · {c.Endpoint}\nEnvironment:  {c.Environment}\n" +
                      $"Limit:        {(body.ContainsKey("limit") ? body["limit"] : "the template's own")}\nMode:         {(check ? "check (dry run)" : "run")}\n\n" +
                      "It runs in Automation Platform with the template's inventory and credentials" + (check ? " and reports what would change." : " and may change those hosts.");
        if (!Dialogs.Confirm("Launch — " + t.Name, confirm, "Launch", danger: !check, typeToConfirm: strict ? t.Name : null, banner: (c.Environment, t.Name))) return;

        _cts?.Cancel(); _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var kind = t.Workflow ? AapClient.JobKind.WorkflowJob : AapClient.JobKind.Job;
        var id = await api.LaunchAsync(t.Id, t.Workflow, body, CancellationToken.None);
        _aapRunning = (kind, id);
        // The audit trail: who, what, where and the job id. Never the extra vars, survey answers or passwords.
        AuditLog.Write("you", "ansible", "AAP launch " + t.Name, $"{c.Name}; job {id}{(body.ContainsKey("limit") ? "; limit " + body["limit"] : "")}{(check ? "; check" : "")}");
        _out.Text = $"$ {t.Name}  —  job {id} on {c.Name}\n";
        _status.Text = $"{t.Name}: job {id} is running in Automation Platform… (■ Stop cancels it)";
        string st = "";
        try
        {
            int last = 0;
            var seen = new HashSet<string>();
            while (true)
            {
                (st, _) = await api.StatusAsync(kind, id, ct);
                if (kind == AapClient.JobKind.WorkflowJob)
                    foreach (var line in await api.WorkflowNodesAsync(id, ct)) { if (seen.Add(line)) Append(Redaction.Mask(line)); }
                else
                {
                    var (lines, next) = await api.EventsAsync(kind, id, last, ct);
                    last = next;
                    foreach (var line in lines) Append(Redaction.Mask(line));
                }
                if (AapClient.Finished(st)) break;
                await Task.Delay(AapPollEvery, ct);
            }
        }
        catch (OperationCanceledException)
        {
            try { await api.CancelAsync(kind, id, CancellationToken.None); Append($"■ cancel requested for job {id}"); AuditLog.Write("you", "ansible", "AAP cancel " + t.Name, $"{c.Name}; job {id}"); }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.Net.Http.HttpRequestException) { Append("✕ cancel failed: " + ex.Message); }
            throw;
        }
        finally { _aapRunning = null; }
        _status.Text = st == "successful" ? $"{t.Name}: job {id} finished successfully." : $"{t.Name}: job {id} ended “{st}” — see the output.";
        AuditLog.Write("you", "ansible", "AAP job finished", $"{c.Name}; job {id}; {st}");
    }

    internal void AapSelectForTest(string providerId, string template, string limit, bool check, string vars)
    {
        _aapConn.SelectedItem = _aapConn.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (i.Tag as ProviderConfig)?.Id == providerId);
        _aapTemplate.SelectedItem = (_aapTemplate.ItemsSource as IEnumerable<AapTemplate>)?.FirstOrDefault(x => x.Name == template);
        _aapLimit.Text = limit; _aapCheck.IsChecked = check; _aapVars.Text = vars;
    }
    internal Task AapLoadForTest() => AapLoadAsync();
    internal Task AapLaunchForTest() => AapLaunchAsync();
    internal void StopForTest() => _cts?.Cancel();
    internal bool AapRunningForTest => _aapRunning != null;

    public void Dispose() => _cts?.Cancel();

    internal string OutputForTest => _out.Text;
    internal string StatusForTest => _status.Text;
    internal void SelectForTest(Func<HostEntry, bool> pick) { foreach (var i in _hosts.Items.OfType<ListBoxItem>()) i.IsSelected = pick((HostEntry)i.Tag); }
    internal Task RunForTest(string title, string command, bool changes) => Go(title, command, changes);
    internal void SetPlaybookForTest(string path, bool check) { _playbook.Text = path; _check.IsChecked = check; }
}
