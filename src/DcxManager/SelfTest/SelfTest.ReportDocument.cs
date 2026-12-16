using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DcxManager.Mail;
using DcxManager.Reports;
using DcxManager.Services;
using DcxManager.Views;

namespace DcxManager;

// SelfTest: the report screens as documents (0.6.55). A canned report on Reports, and the shared findings list of the mail
// checks, rendered off screen to shots\report.png / shots\mail-findings.png, plus the HTML export beside them.
public static partial class SelfTest
{
    private static async Task ReportDocumentAsync(SelfTestRun run)
    {
        try
        {
            const string host = "web-01.example.test";
            var r = new ServerReport
            {
                Title = "Health & log report — " + host, Hosts = { host }, Window = "24 hours ago", Health = "degraded", Engine = "built-in checks",
                Summary = "The server is up and serving, but memory pressure killed a Java process twice overnight and one filesystem is close to full. SSH is being probed from one address; key-only sign-in means none of the attempts can succeed.",
                Findings =
                {
                    new Finding { Host = host, Severity = "high", Title = "Out-of-memory killer ran twice", Source = "rule",
                        Detail = "The kernel killed the largest process (java, PID 1234) at 02:14 and 03:40. Nothing restarted it the second time.",
                        Evidence = "[critical] ×2  Out of memory: Killed process 1234 (java) total-vm:6123456kB",
                        Recommendation = "Cap the JVM heap below the free memory, or add swap, then make the service restart on failure.",
                        Commands = { "free -h", "systemctl status app.service --no-pager", "journalctl -k --since \"24 hours ago\" | grep -i oom" } },
                    new Finding { Host = host, Severity = "medium", Title = "/var is 91% full", Source = "rule",
                        Detail = "At the current rate of growth it fills in about four days. Most of it is journal and package cache.",
                        Recommendation = "Vacuum the journal to a size limit and clean the package cache.",
                        Commands = { "sudo journalctl --vacuum-size=500M", "du -xh /var --max-depth=2 | sort -h | tail" } },
                    new Finding { Host = host, Severity = "medium", Title = "350 failed SSH logins from one address", Source = "rule",
                        Detail = "All from 203.0.113.5 for invalid user names. Password sign-in is off, so these cannot succeed, but they fill the log.",
                        Evidence = "[error] ×350  Failed password for invalid user admin from 203.0.113.5 port 4242 ssh2",
                        Recommendation = "Rate-limit or block the address at the firewall." },
                    new Finding { Host = host, Severity = "low", Title = "Twelve package updates waiting, two of them security", Source = "rule",
                        Recommendation = "Apply them in the next maintenance window.", Commands = { "sudo apt list --upgradable" } },
                },
                NextSteps = { "Fix the Java heap first: it is the only finding that took the service down.", "Free space on /var before the weekend.", "Block 203.0.113.5 at the edge firewall." },
                Evidence = { new EvidenceSection { Host = host, Id = "kernel", Title = "kernel", Digest = "[critical] ×2  Out of memory: Killed process 1234 (java)", RawLines = 2 } },
            };
            // A Reports screen of its own, laid out at a desktop size (the live one shares the window with the sidebar and
            // the AI pane, which leaves the shot too narrow to judge the page).
            var view = new ReportView();
            var frame = new Grid(); frame.Children.Add(view);
            view.ShowReport(r);
            var shots = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(run.ReportPath)!, "shots")).FullName;
            SnapElement(frame, 1500, 1400, Path.Combine(shots, "report.png"));
            await run.Settle(100);
            var cards = Menus.Descendants<Border>(view).Count(b => b.Style == (Style)Application.Current.Resources["Card"]);
            if (cards > 0) throw new Exception($"{cards} boxed card(s) left in the report document");
            var texts = Menus.Descendants<TextBlock>(view).Select(t => t.Text).ToList();
            foreach (var want in new[] { "HEALTH & LOG REPORT", "DEGRADED", "1 high  ·  2 medium  ·  1 low", "Findings", "Next steps" })
                if (!texts.Contains(want)) throw new Exception("report document is missing \"" + want + "\"");
            var copies = Menus.Descendants<Button>(view).Count(b => b.Content as string == "Copy");
            var runs = Menus.Descendants<Button>(view).Count(b => b.Content as string == "Run…");
            if (copies != 6 || runs != 6) throw new Exception($"command actions: {copies} Copy, {runs} Run… (want 6 each)");
            var html = ReportEngine.Html(r);
            if (html.Contains("class=\"f\" style=") || !html.Contains("<section class=\"f\">") || !html.Contains("<span>$ </span>sudo journalctl")) throw new Exception("HTML export is not the document layout");
            File.WriteAllText(Path.Combine(shots, "report.html"), html);
            view.Dispose();

            // The mail checks' findings (Mail server checks, Toolbox → Mail domain / Email headers) in the same style.
            var src = new ObservableCollection<MailFinding>
            {
                new("good", "MX", "10 mx1.example.test → 192.0.2.10"),
                new("bad", "DMARC", "no DMARC record on _dmarc.example.test", "add _dmarc.example.test TXT \"v=DMARC1; p=none; rua=mailto:dmarc@example.test\" to start monitoring"),
                new("warn", "SPF", "SPF ends in ~all (soft fail): forged mail is marked, not refused", "end the record in -all once every sender is listed"),
                new("good", "SPF", "v=spf1 mx include:_spf.example.test ~all — 3 DNS lookups of 10"),
                new("info", "DKIM", "no key found under the 12 common selectors — give the selector from a DKIM-Signature header (s=)"),
            };
            var holder = new Grid();
            var list = Views.Toolbox.ToolboxUi.Findings(src, holder);
            holder.Children.Add(list);
            SnapElement(holder, 980, 720, Path.Combine(shots, "mail-findings.png"));   // lays it out, so the template parts exist
            var mailTexts = Menus.Descendants<TextBlock>(list).Select(t => t.Text).ToList();
            foreach (var want in new[] { "Needs attention", "PROBLEM", "WARNING", "Passed and informational" })
                if (!mailTexts.Contains(want)) throw new Exception("mail findings missing \"" + want + "\"");
            run.Ok($"report screens as documents: Reports shows a canned report with no boxed cards, severity counts, sections and {copies} commands with Copy / Run…; the HTML export uses the same layout; the mail findings list groups problems first; rendered report.png, mail-findings.png, report.html");
        }
        catch (Exception ex) { run.Fail("report document", ex); }
    }

    /// <summary>Renders an element that is not in a window (measured and arranged at the given size) to a PNG.</summary>
    internal static void SnapElement(FrameworkElement el, double width, double height, string path)
    {
        var host = new Border { Child = el, Width = width, Height = height, Padding = new Thickness(18) };
        host.SetResourceReference(Border.BackgroundProperty, "Bg");
        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)width, (int)height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(host);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
        host.Child = null;
    }
}
