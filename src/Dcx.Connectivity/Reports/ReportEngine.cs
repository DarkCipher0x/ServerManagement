using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using DcxManager.Services;
using DcxManager.Ssh;

namespace DcxManager.Reports;

/// <summary>A source of evidence collected over SSH. Commands are read-only.</summary>
public sealed record ReportSource(string Id, string Title, Func<string, string> Command, bool Sudo, bool Default, bool IsLog);

public sealed class ReportOptions
{
    public string Window { get; set; } = "24 hours ago";
    public HashSet<string> Sources { get; set; } = ReportEngine.Sources.Where(s => s.Default).Select(s => s.Id).ToHashSet();
    public List<string> LogFiles { get; set; } = new();
    public bool UseAi { get; set; } = true;
    public string Focus { get; set; } = "";
    /// <summary>0.4.0: include this PC (Windows) — <see cref="LocalReport"/> — with these of its sources and event logs.</summary>
    public bool IncludeLocalPc { get; set; }
    public HashSet<string> LocalSources { get; set; } = LocalReport.Sources.Where(s => s.Default).Select(s => s.Id).ToHashSet();
    public List<string> LocalEventLogs { get; set; } = LocalReport.DefaultEventLogs.ToList();
}

/// <summary>
/// Server/fleet reports: collect → digest (offline) → rule findings (offline) → optional analysis by the registered
/// <see cref="IReportAnalyst"/> (the AI module's, with a JSON schema) → render Markdown/HTML. Reports are kept in the
/// encrypted store (reports.dcx); exports are explicit, user-chosen files. Not AI code: 0.2.0 phase 4 moved it out of Ai\.
/// </summary>
public static class ReportEngine
{
    public static readonly ReportSource[] Sources =
    {
        new("overview", "System overview", _ => "", false, true, false),
        new("journal", "Journal errors & warnings", w => $"journalctl --no-pager -o short-iso -p warning --since {RemoteExec.Quote(w)} | tail -n 6000", true, true, true),
        new("failed", "Failed units", _ => "systemctl --failed --no-pager --no-legend --plain 2>/dev/null", false, true, false),
        new("auth", "Authentication (SSH/sudo)", w => $"(journalctl --no-pager -o short-iso --since {RemoteExec.Quote(w)} -t sshd -t sshd-session -t sudo -t su 2>/dev/null; journalctl --no-pager -o short-iso --since {RemoteExec.Quote(w)} -u ssh -u sshd 2>/dev/null) | grep -Ei 'fail|invalid|accepted|refused|disconnect|authentication|COMMAND' | tail -n 5000", true, true, true),
        new("kernel", "Kernel messages", w => $"journalctl --no-pager -o short-iso -k -p warning --since {RemoteExec.Quote(w)} | tail -n 3000", true, true, true),
        new("disk", "Disk space & inodes", _ => "df -hPT -x tmpfs -x devtmpfs -x squashfs -x overlay 2>/dev/null; echo; df -iP -x tmpfs -x devtmpfs -x squashfs -x overlay 2>/dev/null | awk 'NR==1 || $5+0 > 70'", false, true, false),
        new("ports", "Listening ports", _ => "ss -tulpnH 2>/dev/null | awk '{print $1, $5, $7}' | sort -u | head -150", true, true, false),
        new("updates", "Pending updates", _ => "if command -v apt-get >/dev/null; then apt list --upgradable 2>/dev/null | tail -n +2 | wc -l; apt list --upgradable 2>/dev/null | grep -i secur | head -40; elif command -v dnf >/dev/null; then dnf -q check-update 2>/dev/null | grep -c '^[a-zA-Z0-9]'; dnf -q updateinfo list security 2>/dev/null | head -40; fi", false, true, false),
        new("docker", "Docker containers", _ => "command -v docker >/dev/null && docker ps -a --format '{{.Names}} | {{.Image}} | {{.State}} | {{.Status}}' 2>/dev/null | head -100", true, false, false),
        new("memory", "Top memory / CPU processes", _ => "ps -eo pid,user,pcpu,pmem,rss,comm --sort=-pmem | head -15; echo; ps -eo pid,user,pcpu,pmem,comm --sort=-pcpu | head -10", false, false, false),
        new("timers", "Timers & cron", _ => "systemctl list-timers --all --no-pager --no-legend 2>/dev/null | head -40; crontab -l 2>/dev/null | grep -vE '^\\s*(#|$)'", false, false, false),
    };

    public static readonly string[] Windows = { "1 hour ago", "6 hours ago", "24 hours ago", "3 days ago", "7 days ago" };

    // ---- store (ReportStore, with the store since 0.2.0 phase 6) ----------------------------------------------------

    public static List<ServerReport> Load() => ReportStore.Load();
    public static void Save(ServerReport r) => ReportStore.Save(r);
    public static void Delete(string id) => ReportStore.Delete(id);

    // ---- collect --------------------------------------------------------------------------------------------------

    public static async Task<(List<EvidenceSection> Evidence, ServerFacts? Facts)> CollectAsync(HostEntry host, ReportOptions o, IProgress<string>? progress, CancellationToken ct)
    {
        var list = new List<EvidenceSection>();
        ServerFacts? facts = null;
        foreach (var src in Sources.Where(s => o.Sources.Contains(s.Id)))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"{host.Display}: {src.Title.ToLowerInvariant()}…");
            var sec = new EvidenceSection { Host = host.Display, Id = src.Id, Title = src.Title };
            try
            {
                if (src.Id == "overview")
                {
                    facts = await LinuxProbe.ProbeAsync(host, ct);
                    sec.Digest = facts.Summary();
                }
                else
                {
                    sec.Command = src.Command(o.Window);
                    var r = await SshPool.RunAsync(host, sec.Command, src.Sudo, ct, TimeSpan.FromMinutes(2));
                    var text = r.Output;
                    sec.RawLines = text.Count(c => c == '\n');
                    sec.Digest = src.IsLog ? LogDigest.Render(LogDigest.Digest(text, 40), 5000) : Clip(text, 4000);
                    if (!r.Ok && text.Trim().Length == 0) sec.Error = r.Error.Split('\n')[0];
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { sec.Error = ex.Message.Split('\n')[0]; }
            list.Add(sec);
        }
        foreach (var file in o.LogFiles.Where(f => f.Trim().Length > 0))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"{host.Display}: {file}…");
            var sec = new EvidenceSection { Host = host.Display, Id = "file", Title = "Log file " + file, Command = $"tail -n 5000 {RemoteExec.Quote(file.Trim())}" };
            try
            {
                var r = await SshPool.RunAsync(host, sec.Command, true, ct, TimeSpan.FromMinutes(2));
                sec.RawLines = r.Output.Count(c => c == '\n');
                sec.Digest = LogDigest.Render(LogDigest.Digest(r.Output, 30), 4000);
                if (!r.Ok) sec.Error = r.Error.Split('\n')[0];
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { sec.Error = ex.Message.Split('\n')[0]; }
            list.Add(sec);
        }
        return (list, facts);
    }

    // ---- offline rules --------------------------------------------------------------------------------------------

    public static List<Finding> Rules(HostEntry host, ServerFacts? f, List<EvidenceSection> ev)
    {
        var x = new List<Finding>();
        var sudo = host.Username == "root" ? "" : "sudo ";
        void Add(string sev, string title, string detail, string rec, params string[] cmds) =>
            x.Add(new Finding { Host = host.Display, Severity = sev, Title = title, Detail = detail, Recommendation = rec, Commands = cmds.ToList() });

        if (f != null)
        {
            foreach (var d in f.Disks)
                if (d.Percent >= 95) Add("critical", $"{d.Mount} is {d.Percent:0}% full", d.Text, "Free space now — full filesystems break logging, databases and package updates.", $"{sudo}du -xh --max-depth=2 {RemoteExec.Quote(d.Mount)} 2>/dev/null | sort -rh | head -20", $"{sudo}journalctl --vacuum-size=200M");
                else if (d.Percent >= 85) Add("high", $"{d.Mount} is {d.Percent:0}% full", d.Text, "Plan a clean-up or grow the volume.", $"{sudo}du -xh --max-depth=2 {RemoteExec.Quote(d.Mount)} 2>/dev/null | sort -rh | head -20");
            if (f.MemPercent >= 92) Add("high", $"Memory {f.MemPercent:0}% used", $"{Fmt.Bytes(f.MemTotal - f.MemAvailable)} of {Fmt.Bytes(f.MemTotal)}", "Check the top consumers; consider swap or more RAM.", "ps -eo pid,user,pmem,rss,comm --sort=-pmem | head -15");
            if (f.SwapTotal > 0 && f.SwapUsed * 100.0 / f.SwapTotal > 60) Add("medium", "Heavy swap use", $"{Fmt.Bytes(f.SwapUsed)} of {Fmt.Bytes(f.SwapTotal)} swap", "Sustained swapping hurts latency — find what is resident.", "vmstat 1 5");
            if (f.Cpus > 0 && double.TryParse(f.Load.Split(' ')[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var l1) && l1 > f.Cpus * 1.5)
                Add("medium", $"Load {l1:0.0} on {f.Cpus} CPUs", "Load average " + f.Load, "Check CPU and I/O wait.", "top -bn1 | head -25", "vmstat 1 5");
            if (f.RebootRequired) Add("medium", "Reboot required", "Kernel or core libraries were updated.", "Schedule a reboot window.", "cat /var/run/reboot-required.pkgs 2>/dev/null");
            foreach (var u in f.FailedUnits) Add("high", $"Unit {u} failed", "systemd reports the unit as failed.", "Inspect the status and journal, fix, then restart.", $"systemctl status {RemoteExec.Quote(u)} --no-pager -l", $"{sudo}journalctl -u {RemoteExec.Quote(u)} -n 80 --no-pager");
            if (f.Uptime.TotalDays > 180) Add("low", $"Up {f.Uptime.TotalDays:0} days", "Long uptimes usually mean an unpatched kernel.", "Check for kernel updates and reboot in a window.");
        }

        var auth = ev.FirstOrDefault(e => e.Id == "auth");
        if (auth != null && auth.Digest.Length > 0)
        {
            var fails = Regex.Matches(auth.Digest, @"\[(error|critical)\] ×(\d+)[^\n]*(Failed password|Invalid user|authentication failure|invalid user)", RegexOptions.IgnoreCase)
                .Sum(m => int.Parse(m.Groups[2].Value));
            if (fails >= 200) Add("medium", $"{fails} failed SSH logins", "Brute-force noise on the SSH port.", "Use key-only auth, fail2ban/sshguard, or restrict SSH by source IP.", "grep -E '^(PasswordAuthentication|PermitRootLogin)' /etc/ssh/sshd_config /etc/ssh/sshd_config.d/* 2>/dev/null", "fail2ban-client status sshd 2>/dev/null");
            else if (fails >= 20) Add("low", $"{fails} failed SSH logins", "Some failed authentication attempts.", "Review the sources; consider fail2ban.");
            if (Regex.IsMatch(auth.Digest, @"Accepted password for root", RegexOptions.IgnoreCase)) Add("medium", "Root logged in with a password", "Password logins as root were accepted.", "Prefer keys and PermitRootLogin prohibit-password.");
        }

        var kern = ev.FirstOrDefault(e => e.Id == "kernel");
        if (kern != null && Regex.IsMatch(kern.Digest, @"(?i)out of memory|oom-kill|killed process")) Add("high", "OOM killer fired", "The kernel killed processes for memory.", "Find the culprit and set memory limits.", $"{sudo}journalctl -k --no-pager | grep -iE 'oom|killed process' | tail -20");
        if (kern != null && Regex.IsMatch(kern.Digest, @"(?i)i/o error|ext4-fs error|xfs.*error|blk_update_request")) Add("critical", "Storage I/O errors", "The kernel logged disk or filesystem errors.", "Check SMART / the provider's block storage and back up now.", $"{sudo}journalctl -k --no-pager | grep -iE 'i/o error|ext4|xfs|blk_' | tail -30");

        foreach (var sec in ev.Where(e => e.Id is "journal" or "file"))
        {
            var crit = sec.Digest.Split('\n').Where(l => l.StartsWith("[critical]")).Take(3).ToList();
            foreach (var c in crit) Add("high", "Critical log pattern" + (sec.Id == "file" ? " in " + sec.Title[9..] : ""), c, "Investigate this pattern first.");
        }

        var upd = ev.FirstOrDefault(e => e.Id == "updates");
        if (upd != null && int.TryParse(upd.Digest.Split('\n').FirstOrDefault()?.Trim(), out var n) && n > 0)
        {
            bool security = upd.Digest.Contains("secur", StringComparison.OrdinalIgnoreCase) || upd.Digest.Split('\n').Length > 2;
            Add(security ? "medium" : "low", $"{n} package update(s) pending" + (security ? " (incl. security)" : ""), Clip(upd.Digest, 600), "Patch in a maintenance window.");
        }

        var dock = ev.FirstOrDefault(e => e.Id == "docker");
        if (dock != null)
            foreach (var line in dock.Digest.Split('\n').Where(l => l.Contains("| exited", StringComparison.OrdinalIgnoreCase) || l.Contains("restarting", StringComparison.OrdinalIgnoreCase)).Take(5))
                Add("low", "Container not running: " + line.Split('|')[0].Trim(), line.Trim(), "Check its logs; remove it if it is no longer needed.", $"{sudo}docker logs --tail 80 {RemoteExec.Quote(line.Split('|')[0].Trim())}");

        foreach (var e in ev.Where(e => e.Error.Length > 0)) x.Add(new Finding { Host = host.Display, Severity = "info", Title = $"Couldn't collect: {e.Title}", Detail = e.Error, Source = "rule" });
        return x;
    }

    public static string HealthOf(IEnumerable<Finding> f)
    {
        var list = f.ToList();
        if (list.Any(x => x.Severity == "critical")) return "critical";
        if (list.Any(x => x.Severity is "high" or "medium")) return "degraded";
        return "ok";
    }

    // ---- analysis: the registered IReportAnalyst (the AI module's; see Ai\ReportAnalyst.cs) ----------------------------

    public static int Rank(string sev) => sev switch { "critical" => 5, "high" => 4, "medium" => 3, "low" => 2, _ => 1 };

    // ---- run ------------------------------------------------------------------------------------------------------

    /// <summary>Full pipeline for one or more hosts. AI failures never lose the offline report — they're noted on it.</summary>
    public static async Task<ServerReport> RunAsync(IReadOnlyList<HostEntry> hosts, ReportOptions o, IProgress<string>? progress, CancellationToken ct)
    {
        int targets = hosts.Count + (o.IncludeLocalPc ? 1 : 0);
        var r = new ServerReport
        {
            Title = targets == 1 ? (o.IncludeLocalPc ? $"This PC report — {Environment.MachineName}" : $"Health report — {hosts[0].Display}") : $"Fleet report — {targets} systems",
            Hosts = hosts.Select(h => h.Display).ToList(), Window = o.Window, Notes = o.Focus,
        };
        if (o.IncludeLocalPc)
        {
            // This PC first (0.4.0): Windows' own sources, the same digest / rules / AI pipeline as the servers.
            r.Hosts.Insert(0, LocalReport.Display);
            try
            {
                var (ev, facts, events) = await LocalReport.CollectAsync(o, progress, ct);
                r.Evidence.AddRange(ev);
                r.Findings.AddRange(LocalReport.Rules(facts, events, ev));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { r.Findings.Add(new Finding { Host = LocalReport.Display, Severity = "high", Title = "This PC couldn't be examined", Detail = ex.Message.Split('\n')[0], Recommendation = "See the error log; WMI and wevtutil must be available." }); }
        }
        using var gate = new SemaphoreSlim(3);
        var results = await Task.WhenAll(hosts.Select(async h =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var (ev, facts) = await CollectAsync(h, o, progress, ct);
                return (ev, rules: Rules(h, facts, ev));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return (new List<EvidenceSection>(), rules: new List<Finding> { new() { Host = h.Display, Severity = "high", Title = "Host unreachable", Detail = ex.Message.Split('\n')[0], Recommendation = "Check the network path, SSH service and credentials." } });
            }
            finally { gate.Release(); }
        }));
        foreach (var (ev, rules) in results) { r.Evidence.AddRange(ev); r.Findings.AddRange(rules); }
        r.Findings = r.Findings.OrderByDescending(f => Rank(f.Severity)).ToList();
        r.Health = HealthOf(r.Findings);
        int crit = r.Findings.Count(f => f.Severity == "critical"), high = r.Findings.Count(f => f.Severity == "high");
        r.Summary = r.Findings.Count(f => f.Severity != "info") == 0
            ? $"No problems detected by the offline checks across {targets} system(s)."
            : $"Offline checks found {r.Findings.Count(f => f.Severity != "info")} issue(s){(crit + high > 0 ? $" — {crit} critical, {high} high" : "")}.";

        // No analyst registered (AI off): the offline report is the whole report, with nothing said about AI.
        if (o.UseAi && ReportAnalysis.Current is { } analyst)
        {
            if (analyst.WhyNot() is { } why) r.AiNote = "AI analysis skipped: " + why;
            else
            {
                progress?.Report("AI analysis…");
                try { await analyst.AnalyzeAsync(r, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { r.AiNote = "AI analysis failed (offline report kept): " + ex.Message.Split('\n')[0]; }
            }
        }
        return r;
    }

    // ---- render ---------------------------------------------------------------------------------------------------

    public static string Markdown(ServerReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {r.Title}");
        sb.AppendLine();
        sb.AppendLine($"- **Generated:** {r.Created:yyyy-MM-dd HH:mm} by {AppInfo.FooterLine}");
        sb.AppendLine($"- **Hosts:** {string.Join(", ", r.Hosts)}");
        sb.AppendLine($"- **Window:** since {r.Window}");
        sb.AppendLine($"- **Health:** {r.Health.ToUpperInvariant()}");
        sb.AppendLine($"- **Analysis:** {(r.AiUsed ? "rules + " + r.Engine : r.Engine)}");
        if (r.AiNote.Length > 0) sb.AppendLine($"- **Note:** {r.AiNote}");
        sb.AppendLine();
        sb.AppendLine("## Summary");
        sb.AppendLine(r.Summary);
        sb.AppendLine();
        sb.AppendLine("## Findings");
        if (r.Findings.Count == 0) sb.AppendLine("None.");
        foreach (var f in r.Findings)
        {
            sb.AppendLine($"### [{f.Severity.ToUpperInvariant()}] {f.Title}{(r.Hosts.Count > 1 ? " — " + f.Host : "")}");
            if (f.Detail.Length > 0) sb.AppendLine(f.Detail);
            if (f.Evidence.Length > 0) { sb.AppendLine(); sb.AppendLine("Evidence:"); sb.AppendLine("```"); sb.AppendLine(f.Evidence); sb.AppendLine("```"); }
            if (f.Recommendation.Length > 0) { sb.AppendLine(); sb.AppendLine("**Recommendation:** " + f.Recommendation); }
            if (f.Commands.Count > 0) { sb.AppendLine(); sb.AppendLine("```sh"); foreach (var c in f.Commands) sb.AppendLine(c); sb.AppendLine("```"); }
            sb.AppendLine($"_source: {f.Source}_");
            sb.AppendLine();
        }
        if (r.NextSteps.Count > 0)
        {
            sb.AppendLine("## Next steps");
            for (int i = 0; i < r.NextSteps.Count; i++) sb.AppendLine($"{i + 1}. {r.NextSteps[i]}");
            sb.AppendLine();
        }
        sb.AppendLine("## Evidence digest");
        foreach (var e in r.Evidence)
        {
            sb.AppendLine($"### {e.Host} · {e.Title}{(e.RawLines > 0 ? $" ({e.RawLines} lines)" : "")}");
            if (e.Error.Length > 0) sb.AppendLine("_" + e.Error + "_");
            if (e.Digest.Trim().Length > 0) { sb.AppendLine("```"); sb.AppendLine(e.Digest.TrimEnd()); sb.AppendLine("```"); }
        }
        return sb.ToString();
    }

    /// <summary>The report's accent colour (RRGGBB): the theme's live accent, set by the app at start-up; the saved accent
    /// without a UI (0.2.0 phase 6: reports don't reference the WPF theme).</summary>
    public static Func<string> AccentHex { get; set; } = () => AppSettings.Current.AccentColor;

    public static string Html(ServerReport r)
    {
        // 0.6.55: the same document as the app's report screen (ReportDoc): house theme colours, an eyebrow, title and one
        // meta line, health and finding counts, sections under hairlines, findings separated by rules (no cards or pills),
        // severity as a coloured dot and word, commands in one quiet code block. No script: it stays a plain, safe file.
        static string E(string s) => WebUtility.HtmlEncode(s);
        static string P(string s) => E(s).Replace("\n", "<br>");
        static string Sev(string s) => s switch { "critical" => "var(--critical)", "high" => "var(--bad)", "medium" => "var(--warn)", "low" => "var(--info)", _ => "var(--muted)" };
        static string Health(string s) => s switch { "critical" => "var(--critical)", "degraded" => "var(--warn)", "ok" => "var(--good)", _ => "var(--muted)" };
        var accent = "#" + AccentHex();
        var order = new[] { "critical", "high", "medium", "low", "info" };
        var counts = string.Join(" · ", order.Select(s => (s, n: r.Findings.Count(f => f.Severity == s))).Where(x => x.n > 0).Select(x => $"{x.n} {x.s}"));
        var kind = r.Hosts.Count > 1 ? "Fleet report" : r.Window.StartsWith('(') ? "Log analysis" : "Health &amp; log report";
        var sb = new StringBuilder();
        sb.Append($$"""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>{{E(r.Title)}}</title>
            <style>
            :root { --bg:#050909; --surface:#0b1314; --fg:#bcd8d5; --strong:#d6eeeb; --muted:#5a8986; --line:#16302f; --line2:#234746; --accent:{{accent}};
                    --good:#36d27a; --warn:#e8c547; --bad:#ff5f6d; --critical:#ff4d5e; --info:#5b9bff; }
            @media (prefers-color-scheme: light) { :root { --bg:#f1f6f6; --surface:#e3eded; --fg:#08191a; --strong:#000f10; --muted:#4e6e6c; --line:#bcd2d1; --line2:#93b2b0;
                    --good:#137a3f; --warn:#8a6a00; --bad:#b3202e; --critical:#b3202e; --info:#1f4fb0; } }
            * { box-sizing: border-box; }
            body { margin:0; background:var(--bg); color:var(--fg); font:15px/1.6 "Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif; }
            main { max-width: 860px; margin: 0 auto; padding: 48px 24px 72px; }
            .eyebrow { font-weight:600; font-size:12px; letter-spacing:.12em; text-transform:uppercase; color:var(--accent); margin-bottom:8px; }
            h1 { font: 600 28px/1.25 "Segoe UI Variable Display", "Segoe UI", system-ui, sans-serif; color:var(--strong); margin:0 0 8px; }
            .meta { color:var(--muted); font-size:13px; }
            .glance { margin-top:18px; display:flex; flex-wrap:wrap; gap:6px 18px; align-items:center; }
            .tag { font: 600 12px "Cascadia Mono", Consolas, monospace; letter-spacing:.04em; text-transform:uppercase; color:var(--c); white-space:nowrap; }
            .tag::before { content:""; display:inline-block; width:7px; height:7px; border-radius:50%; background:var(--c); margin-right:7px; vertical-align:1px; }
            h2 { font-size:18px; font-weight:600; color:var(--strong); border-bottom:1px solid var(--line); padding-bottom:6px; margin:40px 0 16px; }
            h2 small { font: 400 13px "Cascadia Mono", Consolas, monospace; color:var(--muted); margin-left:10px; }
            p { margin: 0 0 10px; }
            .note { color:var(--warn); font-size:13px; }
            .f + .f { border-top:1px solid var(--line); margin-top:22px; padding-top:22px; }
            .fh { display:flex; justify-content:space-between; gap:16px; align-items:baseline; margin-bottom:6px; }
            .src { color:var(--muted); font-size:13px; text-align:right; }
            .f h3 { font-size:18px; font-weight:600; color:var(--strong); margin:0 0 8px; line-height:1.35; }
            .lbl { font-size:11px; font-weight:600; letter-spacing:.08em; text-transform:uppercase; color:var(--muted); margin:16px 0 4px; }
            .ev { border-left:2px solid var(--line2); padding:2px 0 2px 12px; margin:12px 0 0; color:var(--muted); font: 12.5px/1.55 "Cascadia Mono", Consolas, monospace; white-space:pre-wrap; word-break:break-word; }
            pre.cmd { background:var(--surface); border-radius:2px; padding:10px 14px; margin:12px 0 0; overflow-x:auto; font: 13px/1.6 "Cascadia Mono", Consolas, monospace; color:var(--accent); white-space:pre-wrap; word-break:break-word; }
            pre.cmd span { color:var(--muted); user-select:none; }
            ol { padding-left: 1.6em; } li { margin-bottom: 8px; } li::marker { color: var(--muted); font-family: "Cascadia Mono", Consolas, monospace; }
            h4 { font-size:14px; font-weight:600; color:var(--strong); margin:22px 0 6px; } h4 small { color:var(--muted); font-weight:400; }
            pre.dig { background:var(--surface); border-radius:2px; padding:10px 14px; margin:0; overflow-x:auto; font: 12px/1.55 "Cascadia Mono", Consolas, monospace; white-space:pre-wrap; word-break:break-word; }
            footer { color:var(--muted); font-size:12px; margin-top:56px; padding-top:14px; border-top:1px solid var(--line); }
            a { color:var(--accent); }
            </style></head><body><main>
            """);
        sb.Append($"<div class=\"eyebrow\">DarkCipher Systems · {kind}</div><h1>{E(r.Title)}</h1>");
        sb.Append($"<div class=\"meta\">{r.Created:dd MMM yyyy, HH:mm} · since {E(r.Window)} · {E(r.AiUsed ? "rules + " + r.Engine : r.Engine)} · {E(string.Join(", ", r.Hosts))}</div>");
        sb.Append($"<div class=\"glance\"><span class=\"tag\" style=\"--c:{Health(r.Health)}\">{E(r.Health)}</span><span class=\"meta\">{(counts.Length > 0 ? E(counts) : "no findings")}</span></div>");
        sb.Append($"<h2>Summary</h2><p>{P(r.Summary.Length > 0 ? r.Summary : "No summary.")}</p>");
        if (r.AiNote.Length > 0) sb.Append($"<p class=\"note\">{P(r.AiNote)}</p>");
        sb.Append($"<h2>Findings<small>{r.Findings.Count}</small></h2>");
        if (r.Findings.Count == 0) sb.Append("<p class=\"meta\">Nothing needs attention.</p>");
        foreach (var f in r.Findings)
        {
            var src = (r.Hosts.Count > 1 ? f.Host + " · " : "") + (f.Source == "ai" ? "AI analysis" : f.Source);
            sb.Append($"<section class=\"f\"><div class=\"fh\"><span class=\"tag\" style=\"--c:{Sev(f.Severity)}\">{E(f.Severity)}</span><span class=\"src\">{E(src)}</span></div><h3>{E(f.Title)}</h3>");
            if (f.Detail.Length > 0) sb.Append($"<p>{P(f.Detail)}</p>");
            if (f.Evidence.Length > 0) sb.Append($"<div class=\"ev\">{E(f.Evidence)}</div>");
            if (f.Recommendation.Length > 0) sb.Append($"<div class=\"lbl\">Recommendation</div><p>{P(f.Recommendation)}</p>");
            if (f.Commands.Count > 0)
            {
                var prompt = LocalReport.IsLocal(f.Host) ? "PS&gt; " : "$ ";
                sb.Append("<pre class=\"cmd\">").Append(string.Join("\n", f.Commands.Select(c => $"<span>{prompt}</span>{E(c)}"))).Append("</pre>");
            }
            sb.Append("</section>");
        }
        if (r.NextSteps.Count > 0) { sb.Append("<h2>Next steps</h2><ol>"); foreach (var s in r.NextSteps) sb.Append($"<li>{P(s)}</li>"); sb.Append("</ol>"); }
        sb.Append($"<h2>Evidence digest<small>{r.Evidence.Count}</small></h2>");
        foreach (var e in r.Evidence)
            sb.Append($"<h4>{E(e.Host)} · {E(e.Title)}{(e.RawLines > 0 ? $" <small>({e.RawLines} lines)</small>" : "")}</h4>{(e.Error.Length > 0 ? $"<p class=\"meta\">{E(e.Error)}</p>" : "")}{(e.Digest.Trim().Length > 0 ? $"<pre class=\"dig\">{E(e.Digest.TrimEnd())}</pre>" : "")}");
        sb.Append($"<footer>{E(AppInfo.FooterLine)} · Contains operational data about your servers — share with care.</footer></main></body></html>");
        return sb.ToString();
    }

    private static string Clip(string s, int n) => s.Length > n ? s[..n] + "\n…(clipped)" : s;
}
