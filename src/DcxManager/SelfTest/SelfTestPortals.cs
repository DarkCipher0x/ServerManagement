using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using DcxManager.Addons;
using DcxManager.Browser;
using DcxManager.Infra;
using DcxManager.Services;
using DcxManager.Views;

namespace DcxManager;

/// <summary>
/// ADR-032 (0.1.15). The portal browser add-on against a local test web server only (plain HTTP and a self-signed HTTPS
/// server on 127.0.0.1; nothing external is contacted — the one TEST-NET address is refused by offline mode before any
/// connection). Covers the package (and malformed ones), bookmarks in the encrypted store, profiles per environment,
/// TOFU certificate pinning (trust, change, forget), downloads that ask, pop-ups as tabs, Fill sign-in on its own origin
/// only, address redaction, offline mode and the Privacy report. No window or dialog is shown.
/// </summary>
public static class PortalTests
{
    public static async Task RunAsync(MainWindow main, string reportDir, Action<string> ok, Action<string, Exception?> fail, Action<Window, string> snap)
    {
        async Task Settle(int ms = 200)
        {
            await Task.Delay(ms);
            await Application.Current.Dispatcher.InvokeAsync(() => main.UpdateLayout(), DispatcherPriority.ApplicationIdle);
        }
        async Task<bool> Until(Func<bool> cond, int ms = 15000)
        {
            // ADR-132: a tab's view can be replaced while waiting; a fresh view's Core is null for a moment (not yet).
            bool Safe() { try { return cond(); } catch (NullReferenceException) { return false; } }
            // Polled every 25 ms until the deadline (2026-11-28: was 100 ms; the same deadlines, found sooner).
            var until = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < until) { if (Safe()) return true; await Settle(25); }
            return Safe();
        }
        // Checkpoints of the long portal step, kept next to the report (where a run stopped, if it did).
        void Mark(string what) { try { File.AppendAllText(Path.Combine(reportDir, "portal-trace.txt"), $"{DateTime.Now:HH:mm:ss.fff} {what}{Environment.NewLine}"); } catch { } }
        async Task<bool> UntilAsync(Func<Task<bool>> cond, int ms = 15000)
        {
            for (int i = 0; i < ms / 100; i++) { if (await cond()) return true; await Settle(100); }
            return await cond();
        }
        var shots = Directory.CreateDirectory(Path.Combine(reportDir, "shots")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(reportDir, "portals")).FullName;
        var s = AppSettings.Current;
        var (openInWas, folderWas, confirmWas, offlineWas) = (s.PortalOpenIn, s.PortalDownloadFolder, Dialogs.ConfirmForTests, Offline.On);
        var builtInWas = s.PortalBrowserBuiltIn;
        var addedBookmarks = new List<PortalBookmark>();
        HostEntry? host = null; Credential? cred = null;
        InstalledAddon? addon = null;
        TestWeb? http = null, https = null;
        X509Certificate2? certA = null, certB = null;

        string? sampleDir = null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && sampleDir == null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "samples", "addons", "portal-browser"))) sampleDir = Path.Combine(d.FullName, "samples", "addons", "portal-browser");
        string Pack(string name, object manifest, params (string Name, string Text)[] files)
        {
            var path = Path.Combine(work, name + ".dcxaddon");
            if (File.Exists(path)) File.Delete(path);
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            using (var w = new StreamWriter(zip.CreateEntry("addon.json").Open())) w.Write(JsonSerializer.Serialize(manifest));
            foreach (var (n, t) in files) using (var w = new StreamWriter(zip.CreateEntry(n).Open(), new UTF8Encoding(false))) w.Write(t);
            return path;
        }
        object Manifest(string id, string browser = "browser.json", string? entry = null, string[]? permissions = null, string? theme = null) =>
            new { api = 2, id, name = "Self-test portals", version = "1.0.0", publisher = "Self-test", description = "portal browser", browser, entry = entry ?? "", theme = theme ?? "", permissions = permissions ?? Array.Empty<string>() };

        try
        {
            // ---- 1. the package: sample installs as data only; malformed ones are refused -----------------------------
            try
            {
                string pkg;
                if (sampleDir != null) { pkg = Path.Combine(work, "portal-browser.dcxaddon"); if (File.Exists(pkg)) File.Delete(pkg); ZipFile.CreateFromDirectory(sampleDir, pkg); }
                else pkg = Pack("portal-browser", new { api = 2, id = "com.darkcipher.portal-browser", name = "Portal browser", version = "1.0.0", publisher = "DarkCipher Systems", description = "x", browser = "browser.json" },
                    ("browser.json", "{\"name\":\"Portal browser\",\"bookmarks\":[]}"));
                if (AddonPackages.Find("com.darkcipher.portal-browser") is { } old) AddonPackages.Remove(old);
                // Built in since 0.1.17: on by default with no add-on; the switch shows / hides Portals.
                PortalBrowser.SetBuiltIn(true); await Settle(300);
                if (!PortalBrowser.Enabled || !main.NavKeys.Contains("portals")) throw new Exception("built-in portal browser not on without the add-on");
                PortalBrowser.SetBuiltIn(false); await Settle(300);
                // The add-on is still a switch of its own (existing installs): checked with the built-in one off.
                if (PortalBrowser.Enabled) throw new Exception("enabled before install");
                if (main.NavKeys.Contains("portals")) throw new Exception("Portals in the sidebar before install");
                var info = AddonPackages.Inspect(pkg);
                if (info.Refusal != null) throw new Exception("sample refused: " + info.Refusal);
                if (!info.Signature.Contains("no program")) throw new Exception("signature line: " + info.Signature);
                addon = AddonPackages.Install(info, Array.Empty<string>());
                await Settle(300);
                if (!PortalBrowser.Enabled || PortalBrowser.Pack(addon) is not { } pack) throw new Exception("not enabled / pack unreadable after install");
                if (!main.NavKeys.Contains("portals")) throw new Exception("Portals not in the sidebar after install");
                AddonPackages.SetEnabled(addon, false); await Settle(300);
                if (PortalBrowser.Enabled || main.NavKeys.Contains("portals")) throw new Exception("still on after disable");
                AddonPackages.SetEnabled(addon, true); await Settle(300);
                if (!PortalBrowser.Enabled || !main.NavKeys.Contains("portals")) throw new Exception("not back after enable");
                AddonPackages.SetEnabled(addon, false); PortalBrowser.SetBuiltIn(true); await Settle(300);
                if (!PortalBrowser.Enabled || !main.NavKeys.Contains("portals")) throw new Exception("built-in switch must work with the add-on disabled");
                PortalBrowser.SetBuiltIn(false); AddonPackages.SetEnabled(addon, true); await Settle(300);

                var cases = new (string Why, string Pkg)[]
                {
                    ("with an entry program", Pack("m1", Manifest("com.selftest.p1", entry: "run.ps1"), ("browser.json", "{\"name\":\"x\"}"), ("run.ps1", "exit 0"))),
                    ("with permissions", Pack("m2", Manifest("com.selftest.p2", permissions: new[] { "hosts.read" }), ("browser.json", "{\"name\":\"x\"}"))),
                    ("with a theme too", Pack("m3", Manifest("com.selftest.p3", theme: "browser.json"), ("browser.json", "{\"name\":\"x\"}"))),
                    ("browser file missing", Pack("m4", Manifest("com.selftest.p4"))),
                    ("browser file not .json", Pack("m5", Manifest("com.selftest.p5", browser: "browser.txt"), ("browser.txt", "{\"name\":\"x\"}"))),
                    ("not JSON", Pack("m6", Manifest("com.selftest.p6"), ("browser.json", "{name"))),
                    ("unknown field", Pack("m7", Manifest("com.selftest.p7"), ("browser.json", "{\"name\":\"x\",\"script\":\"alert(1)\"}"))),
                    ("javascript: starter", Pack("m8", Manifest("com.selftest.p8"), ("browser.json", "{\"name\":\"x\",\"bookmarks\":[{\"title\":\"a\",\"url\":\"javascript:alert(1)\"}]}"))),
                    ("file: starter", Pack("m9", Manifest("com.selftest.p9"), ("browser.json", "{\"name\":\"x\",\"bookmarks\":[{\"title\":\"a\",\"url\":\"file:///C:/Windows/win.ini\"}]}"))),
                    ("password in a starter address", Pack("m10", Manifest("com.selftest.p10"), ("browser.json", "{\"name\":\"x\",\"bookmarks\":[{\"title\":\"a\",\"url\":\"https://root:pw@192.0.2.1/\"}]}"))),
                    ("51 starters", Pack("m11", Manifest("com.selftest.p11"), ("browser.json", "{\"name\":\"x\",\"bookmarks\":[" + string.Join(",", Enumerable.Range(0, 51).Select(i => $"{{\"title\":\"t{i}\",\"url\":\"https://192.0.2.{i % 250 + 1}/\"}}")) + "]}"))),
                    ("starter with an extra field", Pack("m12", Manifest("com.selftest.p12"), ("browser.json", "{\"name\":\"x\",\"bookmarks\":[{\"title\":\"a\",\"url\":\"https://192.0.2.1/\",\"onclick\":\"x\"}]}"))),
                    ("no name", Pack("m13", Manifest("com.selftest.p13"), ("browser.json", "{\"bookmarks\":[]}"))),
                };
                var accepted = cases.Where(c => AddonPackages.Inspect(c.Pkg).Refusal == null).Select(c => c.Why).ToList();
                if (accepted.Count > 0) throw new Exception("accepted: " + string.Join(", ", accepted));

                // Starter bookmarks: parsed from a valid package, added once, duplicates skipped.
                var starters = Pack("starters", Manifest("com.selftest.starters"), ("browser.json",
                    "{\"name\":\"Lab portals\",\"bookmarks\":[{\"title\":\"PVE (self-test)\",\"url\":\"https://192.0.2.10:8006/\",\"folder\":\"Lab\"},{\"title\":\"NAS (self-test)\",\"url\":\"https://192.0.2.11:5001/\"}]}"));
                var si = AddonPackages.Inspect(starters);
                if (si.Refusal != null) throw new Exception("starter package refused: " + si.Refusal);
                using (var zip = ZipFile.OpenRead(starters)) using (var r = new StreamReader(zip.GetEntry("browser.json")!.Open()))
                {
                    var sp = BrowserPack.Parse(r.ReadToEnd());
                    int n1 = PortalsView.AddStarters(sp.Starters), n2 = PortalsView.AddStarters(sp.Starters);
                    addedBookmarks.AddRange(Portals.All.Where(b => b.Title.EndsWith("(self-test)")));
                    if (n1 != 2 || n2 != 0 || addedBookmarks.Count != 2 || addedBookmarks.First(b => b.Title.StartsWith("PVE")).Folder != "Lab") throw new Exception($"starters added {n1}/{n2}");
                }
                ok($"portal browser built in (0.1.17): on with no add-on, the Settings switch shows / hides Portals; the add-on still works on its own: the sample installs as data only (“{info.Signature}”), Portals appears in the sidebar and follows disable / enable; {cases.Length} malformed packages refused (program, permissions, theme, missing / non-JSON file, unknown field, javascript: / file: / user:password@ starters, > 50 starters, extra field, no name); starter bookmarks added once");
            }
            catch (Exception ex) { fail("portal browser add-on package", ex); }

            // ---- 2. pure rules: addresses, profiles, redaction, downloads, navigation ----------------------------------
            try
            {
                string[] bad = { "", "javascript:alert(1)", "file:///C:/Windows/win.ini", "ftp://192.0.2.1/", "https://root:secret@192.0.2.1/", "not a url", "https://192.0.2.1/" + new string('a', Portals.MaxUrl), "https://192.0.2.1/a b" }; // secret-scan: example
                if (bad.FirstOrDefault(u => Portals.ValidateUrl(u) == null) is { } wrong) throw new Exception("accepted " + wrong[..Math.Min(40, wrong.Length)]);
                if (Portals.ValidateUrl("https://192.0.2.10:8006/#v1:0") != null || Portals.ValidateUrl("http://198.51.100.1/") != null) throw new Exception("refused a valid address");
                if (Portals.Normalize("192.0.2.5:8443") != "https://192.0.2.5:8443") throw new Exception("normalize: " + Portals.Normalize("192.0.2.5:8443"));
                var shown = Portals.Display("https://192.0.2.1:8006/novnc/?console=kvm&vncticket=PVEVNC%3ASECRETX&node=pve&token=abc123#v1");
                if (shown.Contains("SECRETX") || shown.Contains("abc123") || !shown.Contains("node=pve") || !shown.Contains("console=kvm") || !shown.Contains("#v1")) throw new Exception("display: " + shown);
                if (Portals.Display("https://admin:pw@192.0.2.1/").Contains("pw")) throw new Exception("user info shown");
                foreach (var (u, allowed) in new[] { ("https://192.0.2.1/", true), ("http://192.0.2.1/", true), ("about:blank", true), ("data:text/html,x", true), ("file:///C:/", false), ("ms-settings:privacy", false), ("mailto:x@example.com", false), ("javascript:alert(1)", false), ("search-ms:query=x", false) })
                    if (Portals.NavigationAllowed(u, out _) != allowed) throw new Exception($"navigation {u} → {!allowed}");
                var dl = Directory.CreateDirectory(Path.Combine(work, "dl-rules")).FullName;
                var t1 = Portals.SafeTarget(dl, "..\\..\\evil.exe");
                var t2 = Portals.SafeTarget(dl, "CON.txt");
                File.WriteAllText(Path.Combine(dl, "report.txt"), "x");
                var t3 = Portals.SafeTarget(dl, "report.txt");
                if (Path.GetDirectoryName(t1) != dl || Path.GetFileName(t1) != "evil.exe" || Path.GetFileName(t2) != "_CON.txt" || Path.GetFileName(t3) != "report (2).txt") throw new Exception($"safe target: {t1} | {t2} | {t3}");
                if (!Portals.IsRisky("setup.EXE") || !Portals.IsRisky("x.ps1") || Portals.IsRisky("backup.tar.gz")) throw new Exception("risky extensions");

                host = new HostEntry { Name = "selftest-portal-host", Address = "192.0.2.50", Username = "admin", Environment = Envs.Production };
                AppData.Current.Hosts.Add(host);
                var gb = new PortalBookmark { Title = "g", Url = "https://192.0.2.1/" };
                var hb = new PortalBookmark { Title = "h", Url = "https://192.0.2.50/", HostId = host.Id };
                var eb = new PortalBookmark { Title = "e", Url = "https://192.0.2.1/", HostId = host.Id, Environment = Envs.Lab };
                var nb = new PortalBookmark { Title = "n", Url = "https://192.0.2.1/", HostId = host.Id, Profile = "Home lab" };
                if (Portals.ProfileFor(gb) != "dcx-general" || Portals.ProfileFor(hb) != "dcx-production" || Portals.ProfileFor(eb) != "dcx-lab" || Portals.ProfileFor(nb) != "dcx-p-home_lab")
                    throw new Exception($"profiles: {Portals.ProfileFor(gb)} {Portals.ProfileFor(hb)} {Portals.ProfileFor(eb)} {Portals.ProfileFor(nb)}");
                if (Portals.ProfilesInUse().Any(p => !System.Text.RegularExpressions.Regex.IsMatch(p, "^[a-z0-9_-]+$"))) throw new Exception("profile name not WebView2-safe");
                if (Portals.Validate(new PortalBookmark { Title = "x", Url = "https://192.0.2.1/", Profile = "../evil" }) == null) throw new Exception("bad profile name accepted");
                if (PortalUi.HostMenu(host) == null) throw new Exception("no Open web UI in the host menu");
                // TOFU decision table (the same rule as TlsPin): nothing pinned → trust needed; pinned → accept only that one.
                if (Portals.Decide("192.0.2.99:443", "AA") != TlsDecision.NeedsTrust) throw new Exception("unpinned decision");
                ok("portal rules: only http(s) addresses without user:password (javascript:, file:, ftp:, spaces, longer than Portals.MaxUrl = 8,192 refused); token / ticket query values masked in the address; file:, ms-settings:, mailto:, javascript:, search-ms: navigations refused; download names kept in the folder (no ..\\, no CON, (2) on collision), risky types flagged; profiles per environment (general / production from the host / lab override / named “Home lab”) with WebView2-safe names; Open web UI in the host menu");
            }
            catch (Exception ex) { fail("portal rules", ex); }

            // ---- 3. bookmarks are encrypted in data.dcx ---------------------------------------------------------------
            try
            {
                const string marker = "selftest-portal-marker-7Q2";
                var b = new PortalBookmark { Title = "Marker " + marker, Url = $"https://198.51.100.23:8443/{marker}/", Folder = "Self-test" };
                Portals.Upsert(b); addedBookmarks.Add(b);
                var raw = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(SecureStore.DataDir, "data.dcx")));
                if (raw.Contains(marker)) throw new Exception("bookmark in plaintext in data.dcx");
                AppData.Load();
                if (Portals.All.FirstOrDefault(x => x.Id == b.Id)?.Url != b.Url) throw new Exception("bookmark not read back");
                addedBookmarks = Portals.All.Where(x => addedBookmarks.Any(a => a.Id == x.Id)).ToList();
                host = AppData.Current.FindHost(host?.Id) ?? host;
                ok("portal bookmarks: saved in data.dcx (AES-256-GCM, no plaintext address or title), read back after a reload");
            }
            catch (Exception ex) { fail("portal bookmarks encrypted", ex); }

            // ---- 3b. 0.6.33: portals pinned to the hosts panel ------------------------------------------------------------
            try
            {
                var pb = new PortalBookmark { Title = "Pinned PVE (self-test)", Url = "https://198.51.100.24:8006/", Folder = "Self-test" };
                Portals.Upsert(pb); addedBookmarks.Add(pb);
                var hostsFolderWas = main.HostsPage.FolderForTest;
                System.Windows.Controls.TreeViewItem? PortalsTop() => main.HostsPage.FoldersForTest.Items.OfType<System.Windows.Controls.TreeViewItem>().FirstOrDefault(i => i.Tag as string == HostsView.PortalsKey);
                if (!Portals.All.Any(b => b.PinnedToHosts) && PortalsTop() != null) throw new Exception("a Portals node without pinned portals");
                var unsaved = PortalUi.PinMenu(new PortalBookmark { Title = "x", Url = "https://198.51.100.25/" });
                if (unsaved.IsEnabled || PortalUi.PinMenu(pb).Header as string != "📌 Pin to the hosts panel") throw new Exception("pin menu before pinning");
                PortalUi.SetPinned(pb, true);
                await Settle(150);
                var top = PortalsTop() ?? throw new Exception("no 🌐 Portals node in the hosts panel after pinning");
                if (!top.Items.OfType<System.Windows.Controls.TreeViewItem>().Any(i => i.Tag is PortalBookmark x && x.Id == pb.Id)) throw new Exception("the pinned portal isn't under 🌐 Portals");
                if (PortalUi.PinMenu(pb).Header as string != "📌 Unpin from the hosts panel") throw new Exception("pin menu after pinning");
                top.IsSelected = true;   // the node is no folder: the Hosts list keeps what it showed
                await Settle(100);
                if (main.HostsPage.FolderForTest != hostsFolderWas) throw new Exception($"selecting 🌐 Portals changed the hosts folder to “{main.HostsPage.FolderForTest}”");
                // Kept encrypted with the bookmark.
                AppData.Load();
                addedBookmarks = Portals.All.Where(x => addedBookmarks.Any(a => a.Id == x.Id)).ToList();
                host = AppData.Current.FindHost(host?.Id) ?? host;
                pb = Portals.Find(pb.Id) ?? throw new Exception("pinned portal not read back");
                if (!pb.PinnedToHosts) throw new Exception("the pin wasn't saved");
                main.PortalPinsChanged();
                PortalUi.SetPinned(pb, false);
                await Settle(150);
                if (PortalsTop() is { } left && left.Items.OfType<System.Windows.Controls.TreeViewItem>().Any(i => i.Tag is PortalBookmark x && x.Id == pb.Id)) throw new Exception("still listed after unpinning");
                ok("portals pinned to the hosts panel: 📌 Pin / Unpin in the portal's menus (refused until saved), a 🌐 Portals node beside Favourites listing it (selecting the node leaves the Hosts list alone), the pin kept encrypted in data.dcx, gone when unpinned");
            }
            catch (Exception ex) { fail("portals pinned to the hosts panel", ex); }

            // ---- 4. live: a local HTTP page in a tab ------------------------------------------------------------------
            http = TestWeb.Start(null);
            BrowserView? view = null;
            async Task<bool> Nav(BrowserView v, Action start, int ms = 15000)
            {
                var tcs = new TaskCompletionSource<bool>();
                void Done(bool ok2) => tcs.TrySetResult(ok2);
                v.NavigationDone += Done;
                try { start(); return await Task.WhenAny(tcs.Task, Task.Delay(ms)) == tcs.Task && await tcs.Task; }
                finally { v.NavigationDone -= Done; }
            }
            try
            {
                var b = new PortalBookmark { Title = "Local test page", Url = $"http://127.0.0.1:{http.Port}/", Environment = Envs.Lab };
                Portals.Upsert(b); addedBookmarks.Add(b);
                s.PortalOpenIn = "tab";
                view = PortalUi.Open(b) ?? throw new Exception("not opened");
                if (!await Until(() => view.Core != null || view.InitError != null)) throw new Exception("browser did not start");
                if (view.InitError != null) throw new Exception("init: " + view.InitError);
                await Until(() => view.Core!.DocumentTitle == "DCX portal test");
                if (view.Core!.DocumentTitle != "DCX portal test") throw new Exception("page not loaded: " + view.Core.Source);
                if (view.Core.Profile.ProfileName != "dcx-lab" || view.ProfileName != "dcx-lab") throw new Exception("profile " + view.Core.Profile.ProfileName);
                if (view.Core.Profile.IsPasswordAutosaveEnabled || view.Core.Profile.IsGeneralAutofillEnabled || view.Core.Settings.IsReputationCheckingRequired) throw new Exception("password save / autofill / SmartScreen on");
                if (view.Security != WebSecurity.NotSecure) throw new Exception("http shown as " + view.Security);
                if (view.Tab == null || main.Panes.IsFloating(view.Tab) || EnvUi.ForView(view) != Envs.Lab) throw new Exception("tab / environment label");
                if (!(view.Tab.Header as string ?? "").Contains("DCX portal test")) throw new Exception("tab title " + view.Tab.Header);

                // Address redaction on a live page.
                if (!await Nav(view, () => view.Go($"http://127.0.0.1:{http.Port}/tok?token=SECRET123&x=1"))) throw new Exception("token page");
                if (view.AddressText.Contains("SECRET123") || !view.AddressText.Contains("x=1")) throw new Exception("address shows " + view.AddressText);

                // Navigation policy on a live page: script can't reach this PC's files.
                await view.Core.ExecuteScriptAsync("location.href='file:///C:/Windows/win.ini'");
                await Settle(800);
                if ((view.Core.Source ?? "").StartsWith("file:")) throw new Exception("navigated to file:");

                // 0.6.33: pop-ups are blocked by default — window.open gets nothing, no browser view is made, the ⛔ ⧉ list has it.
                int before = BrowserView.Live.Count;
                var got = await view.Core.ExecuteScriptAsync("String(window.open('/popup', '_blank') === null)");
                await Settle(400);
                if (got != "\"true\"" || BrowserView.Live.Count != before || view.PopupsBlocked < 1 || view.BlockedPopupsForTest.LastOrDefault()?.EndsWith("/popup") != true)
                    throw new Exception($"pop-up not blocked by default: window.open null {got}, live {BrowserView.Live.Count} (was {before}), blocked [{string.Join(", ", view.BlockedPopupsForTest)}]");
                var site = Portals.SiteOf(view.Core.Source) ?? throw new Exception("no site for " + view.Core.Source);
                if (site != $"http://127.0.0.1:{http.Port}") throw new Exception("site key " + site);

                // 0.6.33: sound — the tab's mute, and a site muted for good (applied to the open tab at once).
                view.ToggleMute();
                if (!view.IsMuted || !(view.Tab!.Header as string ?? "").EndsWith("🔇")) throw new Exception("tab mute: " + view.Tab!.Header);
                view.ToggleMute();
                if (view.IsMuted) throw new Exception("tab unmute");
                Portals.SetSiteMuted(site, true);
                if (!await Until(() => view.IsMuted)) throw new Exception("site mute not applied to the open tab");
                Portals.SetSiteMuted(site, false);
                if (!await Until(() => !view.IsMuted)) throw new Exception("site unmute not applied");

                // Allowed for the site: a tab in the same profile, closed by the page.
                Portals.SetPopupsAllowed(site, true);
                await view.Core.ExecuteScriptAsync("window.open('/popup', '_blank')");
                BrowserView? pop = null;
                if (!await Until(() => (pop = BrowserView.Live.FirstOrDefault(v => v.IsPopup && v.Core?.DocumentTitle == "DCX popup")) != null)) throw new Exception($"no pop-up tab (live {BrowserView.Live.Count}, was {before})");
                if (pop!.Core!.Profile.ProfileName != "dcx-lab" || pop.Tab == null || !main.Panes.AllTabs.Contains(pop.Tab)) throw new Exception("pop-up profile / tab");
                await pop.Core.ExecuteScriptAsync("window.close()");
                if (!await Until(() => !BrowserView.Live.Contains(pop))) throw new Exception("pop-up tab not closed by window.close()");

                // Downloads: refused when you say no (nothing written), saved to the chosen folder when you say yes.
                var folder = Directory.CreateDirectory(Path.Combine(work, "downloads")).FullName;
                foreach (var f in Directory.GetFiles(folder)) File.Delete(f);
                s.PortalDownloadFolder = folder;
                Dialogs.ConfirmForTests = false;
                view.Go($"http://127.0.0.1:{http.Port}/file.txt");
                if (!await Until(() => view.DownloadsRefused == 1)) throw new Exception("download was not asked about");
                await Settle(500);
                if (Directory.GetFiles(folder).Length > 0) throw new Exception("a refused download was written");
                Dialogs.ConfirmForTests = true;
                view.Go($"http://127.0.0.1:{http.Port}/file.txt");
                if (!await Until(() => view.LastDownloadPath != null && File.Exists(view.LastDownloadPath))) throw new Exception("download not saved");
                if (Path.GetDirectoryName(view.LastDownloadPath) != folder || File.ReadAllText(view.LastDownloadPath!) != "dcx-download-ok") throw new Exception("download path / content " + view.LastDownloadPath);
                lock (Dialogs.SelfTestConfirms) if (!Dialogs.SelfTestConfirms.Any(c => c.Title == "Download" && c.Message.Contains("report.txt") && c.Message.Contains(folder))) throw new Exception("download confirmation text");

                // Fill sign-in: vault password on its own origin (plain HTTP asks first); refused on another origin.
                const string pw = "p@ss\"';</script><b>x\\n";
                cred = new Credential { Name = "selftest-portal-cred", Kind = CredentialKind.Password, Username = "portal-admin", Secret = pw };
                AppData.Current.Credentials.Add(cred);
                b.Url = $"http://127.0.0.1:{http.Port}/login"; b.CredentialId = cred.Id; Portals.Upsert(b);
                if (!await Nav(view, () => view.Go(b.Url))) throw new Exception("login page");
                var r1 = await view.FillSignInAsync();
                await Settle(200);
                var (u1, p1) = (await view.Core.ExecuteScriptAsync("document.getElementById('u').value"), await view.Core.ExecuteScriptAsync("document.getElementById('p').value"));
                if (r1 != "filled" || JsonSerializer.Deserialize<string>(u1) != "portal-admin" || JsonSerializer.Deserialize<string>(p1) != pw) throw new Exception($"fill: {r1} {u1}");
                lock (Dialogs.SelfTestConfirms) if (!Dialogs.SelfTestConfirms.Any(c => c.Title == "Fill sign-in" && c.Danger && c.Message.Contains($"127.0.0.1:{http.Port}"))) throw new Exception("plain-HTTP fill didn't warn naming the host");
                if (!await Nav(view, () => view.Go($"http://localhost:{http.Port}/login"))) throw new Exception("login page (localhost)");
                var r2 = await view.FillSignInAsync();
                var p2 = await view.Core.ExecuteScriptAsync("document.getElementById('p').value");
                if (!r2.StartsWith("refused") || JsonSerializer.Deserialize<string>(p2) != "") throw new Exception($"filled on another origin: {r2}");

                // 0.6.20 (DarkCipher0x: "the "Fill sign-in" isnt working on the webpage … there should be an option to copy
                // password and username and TOTP"): a sign-in in steps gets the user name, then the password when its box
                // appears, then the TOTP code; a form in a shadow root is found; a page with no form offers the copies.
                cred.Totp = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";   // RFC 6238's test secret
                async Task<string> Val(string js) => JsonSerializer.Deserialize<string>(await view.Core!.ExecuteScriptAsync(js)) ?? "";
                if (!await Nav(view, () => view.Go($"http://127.0.0.1:{http.Port}/login2"))) throw new Exception("two-step page");
                var r3 = await view.FillSignInAsync();
                if (r3 != "filled-user" || await Val("document.getElementById('un').value") != "portal-admin" || await Val("document.getElementById('p2').value") != "") throw new Exception($"step 1: {r3}");
                if (!view.BannerText.Contains("password is filled when its box appears")) throw new Exception("step 1 banner: " + view.BannerText);
                await view.Core.ExecuteScriptAsync("document.getElementById('next').click()");
                if (!await UntilAsync(async () => await Val("document.getElementById('p2').value") == pw, 5000)) throw new Exception("the password wasn't filled when its box appeared");
                await view.Core.ExecuteScriptAsync("document.getElementById('go').click()");
                var spec = Totp.Parse(cred.Totp)!;
                if (!await UntilAsync(async () => await Val("document.getElementById('otp').value") is { Length: 6 } code && (code == Totp.Code(spec, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30) || code == Totp.Code(spec, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 - 1)), 5000))
                    throw new Exception("the TOTP code wasn't filled: " + await Val("document.getElementById('otp').value"));
                if (!await Nav(view, () => view.Go($"http://127.0.0.1:{http.Port}/shadow"))) throw new Exception("shadow page");
                var r4 = await view.FillSignInAsync();
                if (r4 != "filled" || await Val("document.getElementById('host').shadowRoot.getElementById('sp').value") != pw || await Val("document.getElementById('host').shadowRoot.getElementById('su').value") != "portal-admin") throw new Exception("shadow root: " + r4);
                if (!await Nav(view, () => view.Go($"http://127.0.0.1:{http.Port}/noform"))) throw new Exception("no-form page");
                var r5 = await view.FillSignInAsync();
                if (r5 != "no-password-field" || !view.BannerText.Contains("Copy from")) throw new Exception($"no form: {r5} / {view.BannerText}");
                foreach (var (part, want) in new[] { ("user", "copied user"), ("password", "copied password"), ("totp", "copied totp") })
                    if (await view.CopyFromVaultAsync(part) != want) throw new Exception("copy " + part);
                cred.Totp = "";
                if (await view.CopyFromVaultAsync("totp") != "no totp") throw new Exception("TOTP copied without a secret");
                // 0.6.20 (DarkCipher0x's screenshot: the ▾ beside Fill sign-in was cut off): no toolbar button is cut off,
                // wide or narrow; narrow tabs show the sign-in buttons as icons.
                foreach (var tabW in new[] { 1400.0, 900.0, 700.0, 560.0 })
                {
                    view.Width = tabW; await Settle(250);
                    if (view.ClippedToolbarForTest() is { Count: > 0 } cut) throw new Exception($"toolbar cut off at {tabW} px: " + string.Join("; ", cut));
                }
                view.Width = double.NaN; await Settle(200);

                // Window mode: the same tab, popped out (pop-out windows are off-screen in the self-test).
                s.PortalOpenIn = "window";
                var w = PortalUi.Open(b) ?? throw new Exception("window mode not opened");
                await Until(() => w.Core != null);
                if (w.Tab == null || !main.Panes.IsFloating(w.Tab)) throw new Exception("not in a window");
                main.Panes.DockBack(w.Tab); await Settle(300);
                main.CloseTab(w.Tab);
                s.PortalOpenIn = "tab";
                main.Panes.Select(view.Tab!); await Settle(300);
                snap(main, Path.Combine(shots, "portal-tab.png"));
                ok("portal tab (local HTTP page): profile “dcx-lab” per environment, password saving / autofill / SmartScreen off, “Not secure” chip, LAB tab label and page title; token masked in the address; file: refused; 0.6.33: window.open blocked by default (nothing returned, no view made, listed under ⛔ ⧉), tab mute and a site muted for good applied to the open tab; with the site allowed, window.open → a tab in the same profile, closed by window.close(); download refused when declined (nothing written) and saved to the chosen folder when accepted; Fill sign-in fills user + a quote/script-laden password on its own origin after the plain-HTTP warning and refuses another origin; 0.6.20: a sign-in in steps gets the user name, then the password when its box appears, then the TOTP code; a form in a shadow root is filled; a page with no form offers ⧉ user name / password / TOTP code (no TOTP secret, none copied); window mode pops the tab out; rendered portal-tab.png");
            }
            catch (Exception ex) { fail("portal tab (local HTTP)", ex); }
            finally { Dialogs.ConfirmForTests = confirmWas; }

            // ---- 4c. a popped-out portal stops when its window closes (0.6.38, DarkCipher0x: a video in a popped-out portal
            // window kept playing after the window was closed, until the app was killed) -----------------------------------
            var chooseWas = Dialogs.ChooseForTests;
            var soundSite = $"http://127.0.0.1:{http!.Port}";
            try
            {
                var sb = new PortalBookmark { Title = "Sound (self-test)", Url = soundSite + "/sound", Environment = Envs.Lab };
                Portals.Upsert(sb); addedBookmarks.Add(sb);
                // The test tone is never heard: a muted page still reports that it plays audio.
                Portals.SetSiteMuted(soundSite, true);
                int heard = 0;
                async Task<(BrowserView V, FloatWindow W)> PlayingInWindow()
                {
                    var v = PortalUi.Open(sb, window: true) ?? throw new Exception("not opened");
                    if (!await Until(() => v.Core != null || v.InitError != null)) throw new Exception("browser did not start");
                    if (v.InitError != null) throw new Exception("init: " + v.InitError);
                    if (!await Until(() => v.Core!.DocumentTitle == "DCX sound")) throw new Exception("sound page not loaded: " + v.Core!.Source);
                    if (!await Until(() => v.IsMuted)) throw new Exception("the test page isn't muted");
                    await v.Core!.ExecuteScriptAsync("go()");
                    if (!await Until(() => v.Core.IsDocumentPlayingAudio, 1500))
                    {
                        // An AudioContext may wait for a click on the page (autoplay rules): one click on its button, through DevTools.
                        foreach (var type in new[] { "mousePressed", "mouseReleased" })
                            await v.Core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", $$"""{"type":"{{type}}","x":40,"y":30,"button":"left","clickCount":1}""");
                        await Until(() => v.Core.IsDocumentPlayingAudio, 4000);
                    }
                    if (v.Core.IsDocumentPlayingAudio) heard++;
                    var w = v.Tab != null ? main.Panes.WindowOf(v.Tab) : null;
                    return (v, w ?? throw new Exception("not in a pop-out window"));
                }
                void NoOrphans(string when)
                {
                    if (BrowserView.Live.FirstOrDefault(x => x.Tab != null && !main.Panes.Contains(x.Tab)) is { } o)
                        throw new Exception($"{when}: a portal browser is still running without a tab ({o.Core?.Source})");
                }

                // The window's close button, "Close them": the browser is closed with its tab.
                var (v1, w1) = await PlayingInWindow();
                Dialogs.ChooseForTests = (1, false);
                w1.Close();
                if (!await Until(() => !BrowserView.Live.Contains(v1))) throw new Exception("closing the window (Close them) left its browser running");
                if (main.Panes.Floats.Contains(w1)) throw new Exception("the closed window is still listed");
                NoOrphans("Close them");

                // The window's close button, "Move them to the main window": the same tab, still playing, in the main window; then closed.
                var (v2, w2) = await PlayingInWindow();
                Dialogs.ChooseForTests = (0, false);
                w2.Close(); await Settle(300);
                if (main.Panes.Floats.Contains(w2) || v2.Tab == null || !main.Panes.Contains(v2.Tab) || main.Panes.IsFloating(v2.Tab) || !BrowserView.Live.Contains(v2))
                    throw new Exception("Move them to the main window didn't bring the tab back");
                main.CloseTab(v2.Tab);
                if (!await Until(() => !BrowserView.Live.Contains(v2))) throw new Exception("the moved tab's browser kept running after the tab was closed");
                NoOrphans("Move them");

                // The tab's own close inside the window: the browser goes, and the emptied window with it.
                var (v3, w3) = await PlayingInWindow();
                main.CloseTab(v3.Tab!); await Settle(300);
                if (BrowserView.Live.Contains(v3) || main.Panes.Floats.Contains(w3)) throw new Exception("closing the tab in its window left the browser or the window");
                NoOrphans("tab close");

                // A tab that reaches a window while it closes (after its tabs were moved) comes back to the main window.
                var (v5, w5) = await PlayingInWindow();
                var late = new System.Windows.Controls.TabItem { Header = "late (self-test)", Content = new System.Windows.Controls.TextBlock() };
                w5.Closing += (_, _) => w5.Frame.Pane.Items.Add(late);   // runs after the window's own handler moved its tabs
                Dialogs.ChooseForTests = (0, false);
                w5.Close(); await Settle(300);
                if (!main.Panes.Contains(late) || main.Panes.IsFloating(late) || main.Panes.LateTabsRescued < 1) throw new Exception("a tab that reached a closing window was left in it");
                main.CloseTab(late);
                main.CloseTab(v5.Tab!);
                NoOrphans("late tab");

                // The safety net: a tab taken out of every pane without being closed (any path) has its browser closed.
                var (v4, _) = await PlayingInWindow();
                int orphansWas = BrowserView.Orphans;
                main.Panes.Remove(v4.Tab!);
                if (!await Until(() => !BrowserView.Live.Contains(v4))) throw new Exception("a portal tab taken out of every pane kept its browser running");
                if (BrowserView.Orphans != orphansWas + 1) throw new Exception("the orphaned browser wasn't counted");
                NoOrphans("orphan");
                ok($"popped-out portal playing sound (muted test tone, playing in {heard}/5): the window's ✕ with “Close them” closes its browser; “Move them to the main window” brings the same tab back, closed with its tab; the tab's ✕ in the window closes browser and window; a tab reaching a closing window comes back to the main window; a portal tab taken out of every pane without being closed has its browser closed (and logged); no browser left without a tab");
            }
            catch (Exception ex) { fail("popped-out portal closes its browser", ex); }
            finally { Dialogs.ChooseForTests = chooseWas; Portals.SetSiteMuted(soundSite, false); }

            // ---- 4b. restored portal tabs (0.6.35, DarkCipher0x's screenshot: a restored portal tab stayed blank and ↻ raised
            // WebView2's "requires its CoreWebView2 prior to the CoreWebView2 being initialized") ----------------------------
            var restoredTabs = new List<System.Windows.Controls.TabItem>();
            try
            {
                var rs = Enumerable.Range(1, 3).Select(i => new PortalBookmark { Title = $"Restored {i} (self-test)", Url = $"http://127.0.0.1:{http!.Port}/", Environment = Envs.Lab }).ToList();
                foreach (var rb in rs) { Portals.Upsert(rb); addedBookmarks.Add(rb); }
                // Before its browser has started, ↻ / F5 / Enter do nothing (WebView2's own Reload would throw).
                var cold = new BrowserView(rs[0], null);
                try { cold.Reload(); cold.ReloadOrStop(); }
                finally { cold.Dispose(); }
                var before = main.Panes.AllTabs.ToHashSet();
                main.RestoreTabs(rs.Select((rb, i) => new Workspace.Entry("portal", rb.Id) { Group = "restore-test", GroupStacked = true, Active = i == 1 }).ToList(), connect: true);
                restoredTabs = main.Panes.AllTabs.Where(t => !before.Contains(t)).ToList();
                var views = restoredTabs.Select(t => t.Content).OfType<BrowserView>().ToList();
                if (views.Count != 3) throw new Exception($"{views.Count} of 3 portal tabs reopened");
                // Untouched for a moment (as after a start), then each tab is shown in turn: every one starts and loads.
                await Settle(1500);
                var stuck = new List<string>();
                foreach (var v in views)
                {
                    main.Panes.Select(v.Tab!);
                    if (!await Until(() => v.Core != null || v.InitError != null, 20000)) { stuck.Add(v.Bookmark.Title + ": browser never started"); continue; }
                    if (v.InitError != null) { stuck.Add(v.Bookmark.Title + ": " + v.InitError); continue; }
                    if (!await Until(() => v.Core!.DocumentTitle == "DCX portal test", 15000)) stuck.Add(v.Bookmark.Title + ": page not loaded (" + v.Core!.Source + ")");
                    if (v.BannerText.Contains("Starting the portal browser")) stuck.Add(v.Bookmark.Title + ": still says it is starting");
                    v.Reload(); v.ReloadOrStop();
                }
                if (stuck.Count > 0) throw new Exception(string.Join("; ", stuck));
                // While the browser starts the tab says so; the first start after 0.6.34 also says the profile is being encrypted.
                var freshDir = Directory.CreateDirectory(Path.Combine(work, "fresh-profile")).FullName;
                if (!PrivateFolders.Prepared(WebHost.UserDataFolder) || WebHost.StartingText(WebHost.UserDataFolder) != "Starting the portal browser…"
                    || !WebHost.StartingText(freshDir).Contains("encrypts its existing profile")) throw new Exception("starting text: " + WebHost.StartingText(freshDir));
                ok("restored portal tabs (0.6.35): a tab says the browser is starting (the first time: that Windows is encrypting its profile) instead of a blank page; ↻ / F5 / Enter before a tab's browser has started do nothing; three portal tabs reopened into a stacked group each start and load their page when shown");
            }
            catch (Exception ex) { fail("restored portal tabs", ex); }
            finally { foreach (var t in restoredTabs) { try { main.CloseTab(t); } catch { } } }

            // ---- 5. live: self-signed HTTPS — refuse, trust (pin), change → refuse, forget → ask again ------------------
            try
            {
                certA = TestWeb.MakeCert("dcx-selftest-a");
                certB = TestWeb.MakeCert("dcx-selftest-b");
                https = TestWeb.Start(certA);
                int port = https.Port;
                var hp = $"127.0.0.1:{port}";
                var b = new PortalBookmark { Title = "Local TLS page", Url = $"https://127.0.0.1:{port}/" };
                Portals.Upsert(b); addedBookmarks.Add(b);
                var v = PortalUi.Open(b) ?? throw new Exception("not opened");
                // ADR-132: the tab's view is replaced by a fresh one when the page moves to a host:port it isn't bound to; v
                // follows the tab.
                BrowserView.ReplacedForTest = (oldView, newView) => { if (ReferenceEquals(oldView, v)) v = newView; };
                string retried = "";
                if (!await Until(() => v.RefusedCert != null))
                {
                    // Seen once in ~10 runs: the first visit of a cold browser ended without a certificate decision (no
                    // refusal and no page). One more visit tells a slow start from a real failure to refuse.
                    var first = $"first visit: {v.Security}, page: '{v.Core?.DocumentTitle}' at {v.Core?.Source}, connections: {https.Connections}, server: {https.LastError ?? "no handshake error"}";
                    await Until(() => v.Core != null);
                    v.Go(b.Url);
                    if (!await Until(() => v.RefusedCert != null)) throw new Exception($"self-signed certificate not refused ({first}; second visit: {v.Security}, page: '{v.Core?.DocumentTitle}' at {v.Core?.Source}, connections: {https.Connections}, server: {https.LastError ?? "no handshake error"})");
                    retried = " (refused only on the second visit; " + first + ")";
                }
                await Until(() => v.Security == WebSecurity.Untrusted, 3000);
                var shaA = TlsPin.Sha256(certA);
                if (v.RefusedCert!.Value.Sha256 != shaA || v.Security != WebSecurity.Untrusted || v.Core!.DocumentTitle == "DCX portal test") throw new Exception($"refusal: {v.Security} {v.RefusedCert?.Sha256[..8]}");
                if (!v.BannerText.Contains(TlsPin.Pretty(shaA))) throw new Exception("banner lacks the fingerprint");
                Dialogs.ConfirmForTests = true;
                if (!v.TrustRefused()) throw new Exception("trust refused");
                if (Portals.Pin(hp)?.Sha256 != shaA) throw new Exception("not pinned");
                if (!await Until(() => v.Core.DocumentTitle == "DCX portal test" && v.Security == WebSecurity.Pinned)) throw new Exception($"pinned page not loaded: {v.Security} “{v.Core.DocumentTitle}”");

                // The server now presents another certificate on the same host:port: refused as CHANGED.
                https.Dispose(); https = null;
                https = TestWeb.Start(certB, port);
                await Settle(300);
                v.Go(b.Url);
                if (!await Until(() => v.RefusedCert is { Decision: TlsDecision.Mismatch })) throw new Exception("changed certificate not refused");
                await Until(() => v.Security == WebSecurity.Changed, 3000);
                if (v.Security != WebSecurity.Changed || !v.BannerText.Contains("CERTIFICATE CHANGED") || Portals.Pin(hp)?.Sha256 != shaA) throw new Exception($"mismatch: {v.Security}");
                lock (Dialogs.SelfTestConfirms) Dialogs.SelfTestConfirms.Clear();
                if (!v.TrustRefused()) throw new Exception("replace refused");
                lock (Dialogs.SelfTestConfirms) if (!Dialogs.SelfTestConfirms.Any(c => c.Title == "Replace trusted certificate" && c.TypeToConfirm == hp)) throw new Exception("replacing didn't ask to type the host:port");
                if (Portals.Pin(hp)?.Sha256 != TlsPin.Sha256(certB)) throw new Exception("not re-pinned");
                if (!await Until(() => v.Security == WebSecurity.Pinned && v.Core.DocumentTitle == "DCX portal test")) throw new Exception("re-pinned page not loaded");

                // 0.6.55 (tester finding): the chip claims security only once a document arrived from that host:port. A
                // server's 404 over the pinned certificate still counts; a load that fails (nothing listening) never says Secure.
                async Task<bool> NavTo(string url, int waitMs = 15000)
                {
                    // A pin just changed replaces its bound view on the UI thread (a queued BeginInvoke): let that run first. A
                    // Background-priority call runs after it (2026-11-28: was a fixed 150 ms wait).
                    await Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background); await Settle(25);
                    var navStart = DateTime.Now; var navFirst = v;
                    navFirst.Go(url);
                    return await ViewSettled(navFirst, navStart, waitMs);
                }
                // Done when the tab's CURRENT view finished a navigation since the start (a view handing the page to another
                // view, ADR-132, isn't done until the new view is).
                async Task<bool> ViewSettled(BrowserView navFirst, DateTime navStart, int waitMs)
                {
                    return await Until(() => ReferenceEquals(v, navFirst) ? navFirst.LastNavigationDone > navStart && !navFirst.RoutingAway : v.Core != null && v.LastNavigationDone > navStart, waitMs);
                }
                Mark("5: pinned A, 404 check");
                if (!await NavTo(b.Url + "missing") || v.Security != WebSecurity.Pinned) throw new Exception($"an HTTP 404 over the pinned certificate shows {v.Security}, not pinned");
                if (v.FillRefusal(b.Url + "missing") is { } fillWhy) throw new Exception("fill refused on the pinned page: " + fillWhy);
                // Three loads that never deliver a page: nothing listening, a listener that closes every connection, and one
                // that accepts and never answers (still pending when checked). None may show a lock.
                async Task ExpectNoLock(string what, string url, bool mayHang)
                {
                    var finished = await NavTo(url, mayHang ? 5000 : 15000);
                    if (!finished && !mayHang) throw new Exception(what + ": the load never completed");
                    if (v.Security is WebSecurity.Secure or WebSecurity.Pinned) throw new Exception($"{what}: shows {v.Security}");
                    if (!finished) v.Core!.Stop();
                }
                var deadL = new TcpListener(IPAddress.Loopback, 0); deadL.Start(); var deadPort = ((IPEndPoint)deadL.LocalEndpoint).Port; deadL.Stop();
                await ExpectNoLock("nothing listening", $"https://127.0.0.1:{deadPort}/", false);
                var closeL = new TcpListener(IPAddress.Loopback, 0); closeL.Start();
                var silentL = new TcpListener(IPAddress.Loopback, 0); silentL.Start();
                var silentHeld = new List<TcpClient>();
                using var listenCts = new CancellationTokenSource();
                _ = Task.Run(async () => { try { while (true) (await closeL.AcceptTcpClientAsync(listenCts.Token)).Dispose(); } catch { } });
                _ = Task.Run(async () => { try { while (true) { var sc = await silentL.AcceptTcpClientAsync(listenCts.Token); lock (silentHeld) silentHeld.Add(sc); } } catch { } });
                try
                {
                Mark("5: no-lock cases");
                    await ExpectNoLock("connection closed", $"https://127.0.0.1:{((IPEndPoint)closeL.LocalEndpoint).Port}/", false);
                    await ExpectNoLock("no answer", $"https://127.0.0.1:{((IPEndPoint)silentL.LocalEndpoint).Port}/", true);
                }
                finally { listenCts.Cancel(); closeL.Stop(); silentL.Stop(); lock (silentHeld) foreach (var sc in silentHeld) sc.Dispose(); }
                // Fill sign-in (0.6.55 review): an allow-list. HTTPS only when Secure or Pinned, plain HTTP only as NotSecure (it
                // asks first), everything else refused; live, the bookmark's own origin after the failed loads is refused.
                foreach (var (fs, allowed) in new (WebSecurity, bool)[] { (WebSecurity.Secure, true), (WebSecurity.Pinned, true), (WebSecurity.None, false), (WebSecurity.Untrusted, false), (WebSecurity.Changed, false), (WebSecurity.NotSecure, false) })
                    if ((Portals.SignInRefusal(b, b.Url, fs) == null) != allowed) throw new Exception($"fill on https in state {fs}: {(allowed ? "refused" : "allowed")}");
                var httpBm = new PortalBookmark { Title = "plain", Url = "http://127.0.0.1:1/" };
                if (Portals.SignInRefusal(httpBm, httpBm.Url, WebSecurity.NotSecure) != null || Portals.SignInRefusal(httpBm, httpBm.Url, WebSecurity.None) == null) throw new Exception("fill on plain http");
                if (v.FillRefusal(b.Url) == null) throw new Exception("fill allowed on the bookmark's origin after a failed load");
                // A cut-short answer from another host whose certificate nobody trusted (cross-host): never Pinned or Secure.
                var certC = TestWeb.MakeCert("dcx-selftest-c");
                var cutL = new TcpListener(IPAddress.Loopback, 0); cutL.Start();
                using var cutCts = new CancellationTokenSource();
                _ = Task.Run(async () =>
                {
                    try
                    {
                        while (true)
                        {
                            var cc = await cutL.AcceptTcpClientAsync(cutCts.Token);
                            _ = Task.Run(async () =>
                            {
                                using (cc)
                                {
                                    try
                                    {
                                        using var cutSsl = new SslStream(cc.GetStream(), false);
                                        await cutSsl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certC, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 });
                                        var hb = new byte[4096]; _ = await cutSsl.ReadAtLeastAsync(hb, 1, throwOnEndOfStream: false);   // the request line is enough
                                        await cutSsl.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: 100000\r\nConnection: close\r\n\r\n<html><title>cut</title>"));
                                        await cutSsl.FlushAsync();
                                    }
                                    catch { }
                                }
                            });
                        }
                    }
                    catch { }
                });
                string cutState;
                try
                {
                    await NavTo($"https://127.0.0.1:{((IPEndPoint)cutL.LocalEndpoint).Port}/", 10000);
                    await Until(() => v.Security == WebSecurity.Untrusted, 3000);
                    cutState = v.Security.ToString();
                    if (v.Security is WebSecurity.Secure or WebSecurity.Pinned) throw new Exception($"a cut-short answer from another host with an untrusted certificate shows {cutState} at {v.Core?.Source} (page '{v.Core?.DocumentTitle}', refused: {v.RefusedCert?.HostPort ?? "none"})");
                }
                finally { cutCts.Cancel(); cutL.Stop(); certC.Dispose(); }
                // The same self-signed certificate on another port of the pinned host (WebView2 caches AlwaysAllow per host,
                // not per port): decided for that port, so neither Secure nor Pinned, fill refused; the pinned port stays pinned.
                if (!await NavTo(b.Url) || !await Until(() => v.Security == WebSecurity.Pinned, 5000)) throw new Exception($"the pinned page didn't come back: {v.Security}");
                using var otherPort = TestWeb.Start(certB);
                var otherUrl = $"https://127.0.0.1:{otherPort.Port}/";
                // Reviewer's sequence: B first (no pin there: refused for B), then pinned A, then back to B (further down).
                await NavTo(otherUrl);
                await Until(() => v.RefusedCert?.HostPort == $"127.0.0.1:{otherPort.Port}", 5000);
                if (v.Security is WebSecurity.Secure or WebSecurity.Pinned) throw new Exception($"first visit to {otherUrl}: {v.Security}");
                if (!await NavTo(b.Url) || !await Until(() => v.Security == WebSecurity.Pinned, 5000)) throw new Exception($"pinned A after B: {v.Security} at {v.Core?.Source}");
                // FillRefusal's own host:port check: the chip still says Pinned (for A), and the address is the bookmark's
                // origin on another port (as when the address moves before the chip catches up). The pin was checked for A, not
                // B, so fill is refused, whatever the chip says.
                var bookmarkUrlWas = b.Url;
                b.Url = otherUrl;
                string? staleWhy;
                try { staleWhy = v.Security == WebSecurity.Pinned ? v.FillRefusal(otherUrl) : "(not pinned)"; }
                finally { b.Url = bookmarkUrlWas; }
                // Refused by the live state (2026-11-28: worked out for that address at fill time) or by the proof check after it.
                if (staleWhy is not ("the certificate was not checked for this address" or "the page has not loaded over a checked certificate")) throw new Exception($"fill on another port while the chip shows Pinned for {Portals.HostPort(new Uri(bookmarkUrlWas))}: {staleWhy ?? "allowed"}");
                await Settle(300);   // the decisions cleared after the last page: nothing reused across ports
                await NavTo(otherUrl);
                await Until(() => v.RefusedCert?.HostPort == $"127.0.0.1:{otherPort.Port}", 5000);
                var otherState = v.Security.ToString();
                if (v.Security is WebSecurity.Secure or WebSecurity.Pinned) throw new Exception($"the pinned certificate on another port shows {otherState} at {v.Core?.Source} (sent to {otherUrl}), page '{v.Core?.DocumentTitle}'");
                // Fill with a bookmark on B itself (so the origin check passes): refused, because B's certificate wasn't accepted.
                b.Url = otherUrl;
                string? otherFill;
                try { otherFill = v.FillRefusal(otherUrl); }
                finally { b.Url = bookmarkUrlWas; }
                if (otherFill == null) throw new Exception($"fill allowed on {otherUrl} (bookmark on that port) after B, pinned A, B");
                // ADR-133: decided by the PROOF of the page B delivered (on a reused allowance) or by B's own refused main-frame
                // request; either way B's content isn't left on screen and the bar names B.
                var bHp = $"127.0.0.1:{otherPort.Port}";
                string bPath;
                if (v.LastRefusedProof is { } lrp && lrp.HostPort == bHp)
                {
                    bPath = "the page's proof (reused allowance), replaced by the refusal page";
                    if (!string.Equals(lrp.LeafSha256, TlsPin.Sha256(certB), StringComparison.OrdinalIgnoreCase) || !lrp.CertificateError) throw new Exception($"B's proof: leaf {lrp.LeafSha256?[..8]}, error {lrp.CertificateError}");
                    if (!await Until(() => v.Core?.DocumentTitle == "Certificate not trusted", 5000) || !v.AddressShown.Contains(otherPort.Port.ToString()) || v.Security != WebSecurity.Untrusted)
                        throw new Exception($"B's content left on screen or the bar lost B: title '{v.Core?.DocumentTitle}', bar '{v.AddressShown}', {v.Security}");
                }
                else if (v.RefusedCert is { } otherRc && otherRc.HostPort == bHp && string.Equals(otherRc.Sha256, TlsPin.Sha256(certB), StringComparison.OrdinalIgnoreCase) && !(v.Proof is { Verified: true } vp && vp.HostPort == bHp))
                    bPath = "B's own refused request";
                else throw new Exception($"the other port's certificate wasn't refused for that port (refused: {v.RefusedCert?.HostPort ?? "none"}, proof {v.Proof?.HostPort} verified {v.Proof?.Verified}, source {v.Core?.Source})");
                // Tester's route (2bee7d4): the page itself navigates to B with an address over 2048 characters (longer than Go()
                // accepts), twice, with a reload of A in between. Neither visit may show Secure or Pinned, and fill is refused.
                async Task ScriptNav(string url)
                {
                    var sStart = DateTime.Now; var sFirst = v;
                    await sFirst.Core!.ExecuteScriptAsync("location.href = " + JsonSerializer.Serialize(url));
                    await ViewSettled(sFirst, sStart, 10000);
                }
                var longB = otherUrl + "?q=" + new string('x', 2100);
                for (int round = 1; round <= 2; round++)
                {
                    if (!await NavTo(b.Url) || !await Until(() => v.Security == WebSecurity.Pinned, 5000)) throw new Exception($"overlong route, round {round}: pinned A not loaded ({v.Security})");
                    await ScriptNav(longB);
                    await Settle(500);
                    b.Url = otherUrl;
                    string? longFill;
                    try { longFill = v.FillRefusal(v.Core?.Source); }
                    finally { b.Url = bookmarkUrlWas; }
                    if (v.Security is WebSecurity.Secure or WebSecurity.Pinned || longFill == null)
                        throw new Exception($"overlong route, round {round}: {v.Security} at {(v.Core?.Source ?? "")[..Math.Min(60, (v.Core?.Source ?? "").Length)]}, fill {(longFill == null ? "allowed" : "refused")}");
                }
                await NavTo(otherUrl);   // a normal-length refused visit to B for the Trust step
                await Until(() => v.RefusedCert?.HostPort == $"127.0.0.1:{otherPort.Port}", 5000);
                // Trusting it reloads the refused address (B), not the page still on screen (A).
                if (!v.TrustRefused()) throw new Exception("trusting the other port refused");
                if (!await Until(() => (v.Core?.Source ?? "").StartsWith(otherUrl) && v.Security == WebSecurity.Pinned, 8000))
                    throw new Exception($"trusting the other port loaded {v.Core?.Source} ({v.Security}), not {otherUrl}");
                if (v.Proof is not { Verified: true } tp || tp.HostPort != bHp || !string.Equals(tp.LeafSha256, Portals.Pin(bHp)?.Sha256, StringComparison.OrdinalIgnoreCase) || v.Core.DocumentTitle != "DCX portal test")
                    throw new Exception($"after trusting B: proof {v.Proof?.HostPort} verified {v.Proof?.Verified}, title '{v.Core.DocumentTitle}'");
                // Two pinned ports of one host with the same certificate: every visit arrives where it was sent and stays pinned
                // (no lost or restarted navigation). ADR-132: a form POST from A to B is refused before it is sent and never
                // turned into a GET (B's server sees neither), the page and bar show the refusal for B.
                foreach (var (navTarget, navName) in new[] { (b.Url, "pinned port A"), (otherUrl, "pinned port B"), (b.Url, "pinned port A again") })
                    if (!await NavTo(navTarget) || !await Until(() => v.Security == WebSecurity.Pinned && (v.Core?.Source ?? "").StartsWith(navTarget), 8000))
                        throw new Exception($"{navName}: at {v.Core?.Source}, {v.Security}");
                int postBase; lock (otherPort.Requests) postBase = otherPort.Requests.Count;
                var postDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnPostDone(bool postOk) => postDone.TrySetResult(postOk);
                v.NavigationDone += OnPostDone;
                try
                {
                    await v.Core!.ExecuteScriptAsync($"(function(){{var f=document.createElement('form');f.method='post';f.action='{otherUrl}posted';var i=document.createElement('input');i.name='x';i.value='1';f.appendChild(i);document.body.appendChild(f);f.submit();}})()");
                    await Task.WhenAny(postDone.Task, Task.Delay(10000));
                }
                finally { v.NavigationDone -= OnPostDone; }
                await Settle(800);
                List<string> postSeen; lock (otherPort.Requests) postSeen = otherPort.Requests.Skip(postBase).ToList();
                if (postSeen.Count > 0 || v.Security is WebSecurity.Pinned or WebSecurity.Secure || !v.BannerText.Contains("was not sent"))
                    throw new Exception($"a form POST to the other pinned port: B's server saw [{string.Join(", ", postSeen)}], chip {v.Security}, banner '{v.BannerText}'");
                string nofavSeen = "";
                var proofMut = new List<string>();
                // ---- ADR-133: positive proof about the page committed in the main frame ----
                if (!await NavTo(b.Url) || !await Until(() => v.Security == WebSecurity.Pinned, 5000)) throw new Exception($"ADR-133: pinned A not loaded ({v.Security})");
                if (v.Proof is not { Verified: true } pA || pA.HostPort != hp || !string.Equals(pA.LeafSha256, Portals.Pin(hp)?.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"ADR-133: no positive proof for pinned A (verified {v.Proof?.Verified}, {v.Proof?.HostPort}, why '{v.Proof?.Unverified}')");
                async Task ExpectUnverified(string what, string url, string? fillOrigin = null)
                {
                    await NavTo(url); await Settle(600);
                    var bw = b.Url; if (fillOrigin != null) b.Url = fillOrigin;
                    string? why;
                    try { why = v.FillRefusal(v.Core?.Source); } finally { b.Url = bw; }
                    if (v.Security is WebSecurity.Secure or WebSecurity.Pinned || why == null) throw new Exception($"ADR-133 {what}: {v.Security}, fill {(why == null ? "allowed" : "refused")}, proof '{v.Proof?.Unverified}'");
                }
                try
                {
                    BrowserView.CdpEventForTest = (ev, json) => ev == "Network.responseReceived" && json.Contains("\"Document\"") ? json.Replace("\"loaderId\":\"", "\"loaderId\":\"x") : json;
                    await ExpectUnverified("loaderId mismatch", b.Url + "loader");
                    BrowserView.CdpEventForTest = (ev, json) => ev == "Security.visibleSecurityStateChanged" ? null : json;
                    await ExpectUnverified("no security event", b.Url + "nosec");
                    BrowserView.CdpEventForTest = (ev, json) => ev == "Network.responseReceived" && json.Contains("\"Document\"") ? json.Replace("\"issuer\":\"", "\"issuer\":\"x") : json;
                    await ExpectUnverified("issuer mismatch", b.Url + "issuer");
                    BrowserView.CdpEventForTest = (ev, json) => ev == "Network.responseReceived" && json.Contains("\"Document\"") ? json.Replace("\"validTo\":", "\"validTo\":1") : json;
                    await ExpectUnverified("validity mismatch", b.Url + "validity");
                    // No security report within 5 s of the page being done: Unverified, and a report arriving later doesn't count.
                    string? heldT = null;
                    BrowserView.CdpEventForTest = (ev, json) => { if (ev == "Security.visibleSecurityStateChanged") { heldT ??= json; return null; } return json; };
                    await NavTo(b.Url + "timeout");
                    await Settle(5800);
                    if (v.Proof?.Unverified?.Contains("5 s") != true || v.Security is WebSecurity.Secure or WebSecurity.Pinned) throw new Exception($"ADR-133 timeout: '{v.Proof?.Unverified}', {v.Security}");
                    BrowserView.CdpEventForTest = null;
                    if (heldT != null) { v.InjectCdpForTest("Security.visibleSecurityStateChanged", heldT); await Settle(300); }
                    if (v.Security is WebSecurity.Secure or WebSecurity.Pinned || v.FillRefusal(v.Core?.Source) == null) throw new Exception($"ADR-133: a security report after the 5 s timeout counted ({v.Security})");
                    // A late event from another page: page C (its own pinned certificate) commits without its security event, then
                    // A's held event arrives. The subject binding rejects it: neither Pinned nor Secure.
                    string? heldA = null;
                    BrowserView.CdpEventForTest = (ev, json) => { if (ev == "Security.visibleSecurityStateChanged") { heldA ??= json; return null; } return json; };
                    await NavTo(b.Url + "held"); await Settle(500);
                    using var certE = TestWeb.MakeCert("dcx-selftest-e");
                    using var srvE = TestWeb.Start(certE);
                    var eHp = $"127.0.0.1:{srvE.Port}"; var eUrl = $"https://{eHp}/";
                    Portals.Trust(eHp, TlsPin.Sha256(certE), "dcx-selftest-e");
                    try
                    {
                        await NavTo(eUrl); await Settle(500);
                        if (heldA == null) throw new Exception("ADR-133 late event: nothing held from A");
                        BrowserView.CdpEventForTest = null;
                        v.InjectCdpForTest("Security.visibleSecurityStateChanged", heldA);
                        await Settle(300);
                        if (v.Security is WebSecurity.Secure or WebSecurity.Pinned || v.Proof?.Unverified == null) throw new Exception($"ADR-133 late event from A on {eHp}: {v.Security}, proof '{v.Proof?.Unverified}'");
                    }
                    finally { Portals.Forget(eHp); }
                    // Mutation tests: with one check removed, the same injected case is no longer caught (the page shows Pinned).
                    async Task ProofMutant(string mut, string what, Func<string, string, string?> hook, string path)
                    {
                        // Start from pinned A (forgetting a pin replaces its bound view a moment later: let that happen first).
                        await Settle(400);
                        if (!await NavTo(b.Url) || !await Until(() => v.Security == WebSecurity.Pinned && v.BoundHostPort == hp, 6000)) throw new Exception($"ADR-133 mutation {mut}: pinned A not loaded first ({v.Security}, bound to {v.BoundHostPort})");
                        BrowserView.MutationsForTest.Add(mut); BrowserView.CdpEventForTest = hook;
                        try { await NavTo(b.Url + path); await Until(() => v.Security == WebSecurity.Pinned, 4000); }
                        finally { BrowserView.MutationsForTest.Clear(); BrowserView.CdpEventForTest = null; }
                        if (v.Security != WebSecurity.Pinned) throw new Exception($"ADR-133 mutation: with {mut} removed, {what} was still caught ({v.Security}, '{v.Proof?.Unverified}')");
                        proofMut.Add(mut);
                    }
                    await ProofMutant("proof-loader", "a loaderId mismatch", (ev, json) => ev == "Network.responseReceived" && json.Contains("\"Document\"") ? json.Replace("\"loaderId\":\"", "\"loaderId\":\"x") : json, "loaderm");
                    await ProofMutant("proof-x509", "an issuer mismatch", (ev, json) => ev == "Network.responseReceived" && json.Contains("\"Document\"") ? json.Replace("\"issuer\":\"", "\"issuer\":\"x") : json, "issuerm");
                    string? heldM = null;
                    if (!await NavTo(b.Url) || !await Until(() => v.Security == WebSecurity.Pinned, 6000)) throw new Exception($"ADR-133 mutation proof-timeout: pinned A not loaded first ({v.Security})");
                    BrowserView.MutationsForTest.Add("proof-timeout");
                    BrowserView.CdpEventForTest = (ev, json) => { if (ev == "Security.visibleSecurityStateChanged") { heldM ??= json; return null; } return json; };
                    try
                    {
                        await NavTo(b.Url + "timeoutm"); await Settle(5800);
                        BrowserView.CdpEventForTest = null;
                        if (heldM != null) { v.InjectCdpForTest("Security.visibleSecurityStateChanged", heldM); await Settle(300); }
                    }
                    finally { BrowserView.MutationsForTest.Clear(); BrowserView.CdpEventForTest = null; }
                    if (v.Security != WebSecurity.Pinned) throw new Exception($"ADR-133 mutation: with proof-timeout removed, a report after 5 s was still refused ({v.Security}, '{v.Proof?.Unverified}')");
                    proofMut.Add("proof-timeout");
                }
                finally { BrowserView.CdpEventForTest = null; BrowserView.MutationsForTest.Clear(); }
                // Long addresses: the proof parses the committed URL itself, so Go()'s 2,048-character cap doesn't touch it; over
                // 8,192 characters nothing is verified.
                if (!await NavTo(b.Url)) throw new Exception("ADR-133: A before the long addresses");
                await ScriptNav(b.Url + "?q=" + new string('y', 2100));
                await Until(() => v.Security == WebSecurity.Pinned, 5000);
                if (v.Security != WebSecurity.Pinned || v.FillRefusal(v.Core?.Source) is { } longWhy) throw new Exception($"ADR-133: a 2,100-character address on pinned A: {v.Security}");
                // Over Portals.MaxUrl the navigation never starts: the page and the bar stay on A, a banner says why, and fill
                // for the long address is refused.
                var longZ = b.Url + "?q=" + new string('z', 8300);
                var beforeLong = v.Core?.Source;
                await ScriptNav(longZ);
                await Settle(800);
                if (v.Core?.Source != beforeLong || v.AddressShown != Portals.Display(beforeLong ?? "") || !v.BannerText.Contains("longer than") || v.FillRefusal(longZ) == null)
                    throw new Exception($"ADR-133: an 8,300-character address: page at {(v.Core?.Source ?? "").Length} characters, bar '{v.AddressShown[..Math.Min(60, v.AddressShown.Length)]}', banner '{v.BannerText}', fill on it {(v.FillRefusal(longZ) == null ? "allowed" : "refused")}");
                // ADR-132: a form POST from pinned A to an unpinned port is refused before it is sent. Opening that address with
                // a GET refuses its certificate (a general view); trusting it opens it with a GET in a view bound to it. The POST
                // is never sent, then or later.
                using (var certF = TestWeb.MakeCert("dcx-selftest-f"))
                using (var srvF = TestWeb.Start(certF))
                {
                    var fHp = $"127.0.0.1:{srvF.Port}";
                    if (!await NavTo(b.Url)) throw new Exception("ADR-133: A before the POST");
                    await v.Core!.ExecuteScriptAsync($"(function(){{var f=document.createElement('form');f.method='post';f.action='https://{fHp}/posted2';var i=document.createElement('input');i.name='x';i.value='1';f.appendChild(i);document.body.appendChild(f);f.submit();}})()");
                    await Settle(1200);
                    int fSent; lock (srvF.Requests) fSent = srvF.Requests.Count;
                    if (fSent != 0 || !v.BannerText.Contains("was not sent")) throw new Exception($"ADR-132: the POST to unpinned {fHp}: its server saw {fSent} request(s), banner '{v.BannerText}'");
                    await NavTo($"https://{fHp}/posted2");
                    if (!await Until(() => v.RefusedCert?.HostPort == fHp, 8000)) throw new Exception($"ADR-132: a GET of {fHp} wasn't refused (refused: {v.RefusedCert?.HostPort ?? "none"}, view bound to {v.BoundHostPort ?? "nothing"})");
                    lock (srvF.Requests) fSent = srvF.Requests.Count;
                    if (fSent != 0) throw new Exception($"ADR-132: {fHp} (no pin) received {fSent} request(s) before it was trusted");
                    try
                    {
                        if (!v.TrustRefused()) throw new Exception("ADR-133: trust after the POST refused");
                        await Until(() => v.Security == WebSecurity.Pinned && (v.Core.Source ?? "").Contains(fHp), 8000);
                        List<string> seen; lock (srvF.Requests) seen = srvF.Requests.ToList();
                        if (seen.Contains("POST /posted2") || !seen.Contains("GET /posted2") || v.Security != WebSecurity.Pinned)
                            throw new Exception($"ADR-133: after trusting a refused POST the server saw [{string.Join(", ", seen)}], chip {v.Security}");
                    }
                    finally { Portals.Forget(fHp); }
                }
                Portals.Forget($"127.0.0.1:{otherPort.Port}");
                if (!await NavTo(b.Url) || !await Until(() => v.Security == WebSecurity.Pinned && v.Core.DocumentTitle == "DCX portal test", 8000)) throw new Exception($"the pinned port didn't stay pinned: {v.Security}, view bound to {v.BoundHostPort ?? "nothing"} (disposed {v.IsDisposedForTest}), at {v.Core?.Source}, title '{v.Core?.DocumentTitle}', refused {v.RefusedCert?.HostPort ?? "none"}, proof {v.Proof?.HostPort} verified {v.Proof?.Verified} '{v.Proof?.Unverified}', banner '{v.BannerText}', A's server saw {https?.Requests.Count} request(s), last {https?.LastRequest}");
                // Fill through the real path on the bookmark's own https origin while the chip is None (its server stopped, so
                // the load fails): refused, and no confirmation is offered (the plain-HTTP question never comes up for https).
                var fillCred = new Credential { Name = "selftest-fill-none", Kind = CredentialKind.Password, Username = "u", Secret = "never-filled" };
                AppData.Current.Credentials.Add(fillCred);
                var credWas = b.CredentialId;
                b.CredentialId = fillCred.Id;
                string fillNone;
                try
                {
                    https.Dispose(); https = null;
                    await NavTo(b.Url);
                    await Until(() => v.Security == WebSecurity.None, 3000);
                    lock (Dialogs.SelfTestConfirms) Dialogs.SelfTestConfirms.Clear();
                    fillNone = await v.FillSignInAsync();
                    lock (Dialogs.SelfTestConfirms)
                        if (!fillNone.StartsWith("refused") || v.Security != WebSecurity.None || Dialogs.SelfTestConfirms.Any(c => c.Title == "Fill sign-in"))
                            throw new Exception($"fill on the https origin with no page: {fillNone}, {v.Security}, confirms: {Dialogs.SelfTestConfirms.Count}");
                }
                finally
                {
                    b.CredentialId = credWas; AppData.Current.Credentials.Remove(fillCred);
                    https ??= TestWeb.Start(certB, port);
                    await Settle(300);
                }
                Mark("5: ADR-132 acceptance set-up");
                // ---- ADR-132 acceptance, counted at the servers: a host:port whose certificate isn't its pin, or that has no pin,
                // receives no request at all, from each favicon variant of A (an ordinary /favicon.ico, a data: icon, a 404 icon).
                using var certQ = TestWeb.MakeCert("dcx-selftest-q");
                using var certY = TestWeb.MakeCert("dcx-selftest-y");
                using var srvPX = TestWeb.Start(certB);   // X: pinned to Y, presents A's certificate (A's allowance would carry it)
                using var srvU = TestWeb.Start(certB);    // no pin, presents A's certificate
                using var srvQ = TestWeb.Start(certQ);    // Q: pinned to its own certificate (a correct, separate pin)
                using var srvPB = TestWeb.Start(certB);   // B2: pinned to A's certificate (another port of the same device)
                using var srvP = TestWeb.Start(null);     // plain HTTP: a page in a general view
                string pxHp = $"127.0.0.1:{srvPX.Port}", uHp = $"127.0.0.1:{srvU.Port}", qHp = $"127.0.0.1:{srvQ.Port}", pbHp = $"127.0.0.1:{srvPB.Port}";
                Portals.Trust(pxHp, TlsPin.Sha256(certY), "dcx-selftest-y");
                Portals.Trust(qHp, TlsPin.Sha256(certQ), "dcx-selftest-q");
                Portals.Trust(pbHp, TlsPin.Sha256(certB), "dcx-selftest-b");
                var mutResults = new List<string>();
                var sessionEvidence = new List<string>();
                try
                {
                int Hits(TestWeb s) { lock (s.Requests) return s.Requests.Count; }
                string? FillOn(string origin) { var bw = b.Url; b.Url = origin; try { return v.FillRefusal(v.Core?.Source ?? origin); } finally { b.Url = bw; } }
                bool Safe(WebSecurity s) => s is not (WebSecurity.Pinned or WebSecurity.Secure);
                const string SubJs = "(function(t){var f=document.createElement('iframe');f.src=t+'iframe';document.body.appendChild(f);var i=new Image();i.src=t+'img.png';var s=document.createElement('script');s.src=t+'s.js';document.body.appendChild(s);var l=document.createElement('link');l.rel='stylesheet';l.href=t+'c.css';document.head.appendChild(l);fetch(t+'fetch',{mode:'no-cors',credentials:'include'}).catch(function(){});})";
                // A fresh view bound to A on one of its page variants: a check never inherits another check's view.
                async Task<string?> FreshA(string variant)
                {
                    Mark("5: fresh A/" + variant);
                    var t0 = DateTime.Now; var old = v;
                    v.ReplaceWith(b.Url + variant, hp);
                    if (!await Until(() => !ReferenceEquals(v, old) && v.Core != null && v.LastNavigationDone > t0, 10000) || !await Until(() => v.Security == WebSecurity.Pinned, 5000))
                        return $"A/{variant} not pinned in a fresh view ({v.Security})";
                    await Settle(400);   // its icon too
                    return null;
                }
                async Task<string?> TopLevel(string variant)
                {
                    foreach (var (target, srv, name) in new[] { (pxHp, srvPX, "X (pinned to Y) presenting A's certificate"), (uHp, srvU, "an unpinned port presenting A's certificate") })
                    {
                        if (await FreshA(variant) is { } bad) return bad;
                        int n0 = Hits(srv);
                        await NavTo($"https://{target}/top"); await Settle(700);
                        var fill = FillOn($"https://{target}/");
                        if (Hits(srv) != n0 || !Safe(v.Security) || fill == null) return $"{name}, opened from A/{variant}: its server saw {Hits(srv) - n0} request(s), chip {v.Security}, fill {(fill == null ? "allowed" : "refused")}";
                    }
                    return null;
                }
                async Task<string?> SubResources(string variant, bool onlyQ = false)
                {
                    if (await FreshA(variant) is { } bad) return bad;
                    var before = new[] { Hits(srvPX), Hits(srvU), Hits(srvQ), Hits(srvPB) };
                    foreach (var t in onlyQ ? new[] { qHp } : new[] { pxHp, uHp, qHp, pbHp }) await v.Core!.ExecuteScriptAsync(SubJs + "('https://" + t + "/')");
                    await Settle(1500);
                    var after = new[] { Hits(srvPX), Hits(srvU), Hits(srvQ), Hits(srvPB) };
                    return before.SequenceEqual(after) ? null : $"iframe, img, script, stylesheet and fetch from A/{variant}: new requests at X {after[0] - before[0]}, unpinned {after[1] - before[1]}, Q {after[2] - before[2]}, B2 {after[3] - before[3]}";
                }
                // QREQ: A sets a cookie (host cookies ignore the port) and posts a form body to B2: B2 receives nothing at all.
                async Task<string?> CrossPost(string variant)
                {
                    if (await FreshA(variant) is { } bad) return bad;
                    int n0 = Hits(srvPB); var before = v;
                    await v.Core!.ExecuteScriptAsync($"(function(){{document.cookie='qreq=1; path=/';var f=document.createElement('form');f.method='post';f.action='https://{pbHp}/posted';var i=document.createElement('input');i.name='qreq';i.value='body';f.appendChild(i);document.body.appendChild(f);f.submit();}})()");
                    await Settle(1500);
                    var seen = Hits(srvPB) - n0;
                    if (seen != 0 || !ReferenceEquals(v, before) || !v.BannerText.Contains("was not sent") || v.AddressShown != Portals.Display(v.Core?.Source ?? "") || !Safe(v.Security) || FillOn($"https://{pbHp}/") == null)
                        return $"a form POST from A/{variant} to B2 (pinned, same certificate): B2 saw {seen} request(s), view {(ReferenceEquals(v, before) ? "kept" : "replaced")}, banner '{v.BannerText}', bar '{v.AddressShown}' for '{v.Core?.Source}', chip {v.Security}";
                    return null;
                }
                // A redirect from A to another host:port (302 after a GET, 307 after a GET and after a POST) is not followed.
                async Task<string?> Redirects(string variant)
                {
                    foreach (var (target, srv) in new[] { (pxHp, srvPX), (uHp, srvU) })
                    foreach (var kind in new[] { "redir", "redir307", "post307" })
                    {
                        if (await FreshA(variant) is { } bad) return bad;
                        int n0 = Hits(srv); var tPort = target[(target.LastIndexOf(':') + 1)..];
                        if (kind == "post307") { await v.Core!.ExecuteScriptAsync($"(function(){{var f=document.createElement('form');f.method='post';f.action='{b.Url}redir307/{tPort}/p';document.body.appendChild(f);f.submit();}})()"); await Settle(1500); }
                        else { await NavTo($"{b.Url}{kind}/{tPort}/{variant}"); await Settle(700); }
                        if (Hits(srv) != n0 || !v.BannerText.Contains("redirect was not followed") || v.BoundHostPort != hp)
                            return $"{kind} from A/{variant} to {target}: its server saw {Hits(srv) - n0} request(s), view bound to {v.BoundHostPort ?? "nothing"}, banner '{v.BannerText}', chip {v.Security}";
                    }
                    return null;
                }
                // A general view (a plain-HTTP page) loads sub-resources from pinned A, then X and the unpinned port: Cancel for
                // every certificate error, so nothing is remembered and nothing reaches any of them.
                async Task<string?> GeneralView()
                {
                    if (await FreshA("") is { } bad) return bad;
                    await NavTo($"http://127.0.0.1:{srvP.Port}/plain"); await Settle(500);
                    if (v.BoundHostPort != null) return $"the plain-HTTP page opened in a view bound to {v.BoundHostPort}";
                    int a0 = Hits(https!), x0 = Hits(srvPX), u0 = Hits(srvU);
                    await v.Core!.ExecuteScriptAsync(SubJs + "('" + b.Url + "')"); await Settle(1200);
                    foreach (var t in new[] { pxHp, uHp }) await v.Core!.ExecuteScriptAsync(SubJs + "('https://" + t + "/')");
                    await Settle(1500);
                    return Hits(https!) == a0 && Hits(srvPX) == x0 && Hits(srvU) == u0 ? null : $"a general view (plain-HTTP page): new requests at A {Hits(https!) - a0}, X {Hits(srvPX) - x0}, unpinned {Hits(srvU) - u0}";
                }
                // ADR-132 (DarkCipher0x, 2026-11-29): WebView2 keeps an AlwaysAllow per host and certificate for the whole browser profile
                // (measured 2026-11-28: a general tab already open while A was trusted reached X and the unpinned port, 5 requests
                // each). A pinned host:port now runs in a profile of its own. Here a general tab is already open when A's bound
                // view accepts its pin; then, with no view made in between, the general tab loads from X (pinned to Y), the
                // unpinned port (both presenting A's certificate) and Q (its own certificate): none of them may receive anything.
                (int Procs, long MB) Browsers()
                {
                    var udf = WebHost.UserDataFolder;
                    int n = 0; long bytes = 0;
                    foreach (var pr in System.Diagnostics.Process.GetProcessesByName("msedgewebview2"))
                        try
                        {
                            using var q = new System.Management.ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {pr.Id}");
                            if (q.Get().Cast<System.Management.ManagementObject>().FirstOrDefault()?["CommandLine"]?.ToString() is { } cl && cl.Contains(udf, StringComparison.OrdinalIgnoreCase)) { n++; bytes += pr.WorkingSet64; }
                        }
                        catch { } finally { pr.Dispose(); }
                    return (n, bytes / (1024 * 1024));
                }
                async Task<string?> SessionShared()
                {
                    var m0 = Browsers();
                    var gb = new PortalBookmark { Title = "Local plain page", Url = $"http://127.0.0.1:{srvP.Port}/plain" };
                    Portals.Upsert(gb); addedBookmarks.Add(gb);
                    var g = PortalUi.Open(gb) ?? throw new Exception("the general tab wasn't opened");
                    try
                    {
                        if (!await Until(() => g.Core != null && g.LastNavigationDone > DateTime.MinValue, 10000)) return "the general tab didn't load";
                        await Settle(500);
                        if (g.BoundHostPort != null) return "the plain page's tab is bound to " + g.BoundHostPort;
                        var m1 = Browsers();
                        // Back to A's tab (a hidden tab's fresh view never starts), the general tab stays open behind it.
                        if (v.Tab != null) main.Panes.Select(v.Tab); await Settle(300);
                        if (await FreshA("") is { } bad) return bad;   // A accepted in its own view, after the general tab started
                        var m2 = Browsers();
                        if (!Portals.IsPinProfile(v.ProfileName) && !BrowserView.MutationsForTest.Contains("shared-profile")) return $"A's bound view runs in '{v.ProfileName}', not a pin profile";
                        if (Portals.IsPinProfile(g.ProfileName) || string.Equals(g.ProfileName, v.ProfileName, StringComparison.OrdinalIgnoreCase) && !BrowserView.MutationsForTest.Contains("shared-profile")) return $"the general tab shares a profile with A ({g.ProfileName})";
                        Mark("5: session-shared: scripts from the general tab");
                        int x0 = Hits(srvPX), u0 = Hits(srvU), q0 = Hits(srvQ);
                        foreach (var t in new[] { pxHp, uHp, qHp }) await g.Core!.ExecuteScriptAsync(SubJs + "('https://" + t + "/')");
                        foreach (var t in new[] { pxHp, uHp }) await g.Core!.ExecuteScriptAsync($"(function(){{try{{new WebSocket('wss://{t}/ws-general');}}catch(e){{}}}})()");
                        await Settle(1500);
                        int x = Hits(srvPX) - x0, u = Hits(srvU) - u0, q = Hits(srvQ) - q0;
                        sessionEvidence.Add($"general tab open before A was trusted (A in {v.ProfileName}, the tab in {g.ProfileName}): new requests at X {x}, unpinned {u}, Q {q}");
                        sessionEvidence.Add($"browser processes for this store: {m0.Procs} ({m0.MB} MB working set) with A's tab; {m1.Procs} ({m1.MB} MB) with the general tab too; {m2.Procs} ({m2.MB} MB) with A in its pin profile");
                        if (x + u + q != 0) return $"a general tab open while A was trusted reached X {x}, the unpinned port {u}, Q {q} (iframe, img, script, stylesheet, fetch, WebSocket)";
                        return g.BoundHostPort == null ? null : "the general view became bound to " + g.BoundHostPort;
                    }
                    finally { try { if (g.Tab != null) main.CloseTab(g.Tab); } catch { } }
                }
                // WebSockets pass no WebResourceRequested, and A's own profile holds A's allowance (any port): a secure WebSocket
                // from the pinned page, a same-origin frame or a dedicated worker reaches another port of its host presenting A's
                // certificate (measured 2026-11-29; a known limitation, docs/SECURITY.md: only a server holding A's private key,
                // reached by A's own page). Recorded per variant as evidence; a shared worker and a service worker are tried and
                // recorded too (the service worker may not reach anything: checked). A's own port keeps its WebSocket (checked).
                async Task<string?> WebSockets()
                {
                    if (await FreshA("") is { } bad) return bad;
                    int Seen(TestWeb s, string path) { lock (s.Requests) return s.Requests.Count(r => r.Contains(path)); }
                    var kinds = new[] { "page", "frame", "worker", "shared" };
                    var before = kinds.ToDictionary(k => k, k => Seen(srvPX, "/ws-" + k) + Seen(srvU, "/ws-" + k));
                    int own0 = Seen(https!, "/ws-own");
                    foreach (var t in new[] { pxHp, uHp })
                    {
                        Mark("5: WebSockets to " + t);
                        string Ws(string k) => $"new WebSocket('wss://{t}/ws-{k}')";
                        await v.Core!.ExecuteScriptAsync($"(function(){{try{{{Ws("page")};}}catch(e){{}}}})()");
                        await v.Core!.ExecuteScriptAsync($"(function(){{var f=document.createElement('iframe');f.srcdoc=\"<script>try{{{Ws("frame")}}}catch(e){{}}<\\/script>\";document.body.appendChild(f);}})()");
                        await v.Core!.ExecuteScriptAsync($"(function(){{try{{new Worker(URL.createObjectURL(new Blob([\"try{{{Ws("worker")}}}catch(e){{}}\"],{{type:'text/javascript'}})));}}catch(e){{}}}})()");
                        await v.Core!.ExecuteScriptAsync($"(function(){{try{{new SharedWorker(URL.createObjectURL(new Blob([\"try{{{Ws("shared")}}}catch(e){{}}\"],{{type:'text/javascript'}})));}}catch(e){{}}}})()");
                    }
                    Mark("5: WebSockets: service worker");
                    var swExpr = $"(async function(){{try{{if(!navigator.serviceWorker)return 'no serviceWorker';await navigator.serviceWorker.register('/sw/{srvPX.Port}.js');return 'registered';}}catch(e){{return 'refused: '+e.name;}}}})()";
                    // Never awaited without a limit: a service worker that doesn't finish registering would hold the test.
                    var swCall = v.Core!.CallDevToolsProtocolMethodAsync("Runtime.evaluate", new System.Text.Json.Nodes.JsonObject { ["expression"] = swExpr, ["awaitPromise"] = true, ["returnByValue"] = true }.ToJsonString());
                    string swState;
                    if (await Task.WhenAny(swCall, Task.Delay(5000)) != swCall) swState = "still registering after 5 s";
                    else try { swState = System.Text.Json.JsonDocument.Parse(swCall.Result).RootElement.GetProperty("result").GetProperty("value").GetString() ?? "?"; } catch { swState = "unknown"; }
                    await v.Core!.ExecuteScriptAsync($"(function(){{try{{new WebSocket('wss://{hp}/ws-own');}}catch(e){{}}}})()");
                    await Settle(2000);
                    var got = kinds.ToDictionary(k => k, k => Seen(srvPX, "/ws-" + k) + Seen(srvU, "/ws-" + k) - before[k]);
                    int own = Seen(https!, "/ws-own") - own0, sw = Seen(srvPX, "/ws-sw");
                    sessionEvidence.Add($"WebSockets from A's bound view to X and the unpinned port (both presenting A's certificate), requests that arrived: page {got["page"]}, same-origin frame {got["frame"]}, dedicated worker {got["worker"]}, shared worker {got["shared"]}, service worker {sw} ({swState}); A's own port {own}");
                    if (sw != 0) return $"a service worker's WebSocket reached another port of A's host ({sw})";
                    if (own < 1) return "A's own WebSocket was blocked too";
                    return null;
                }                // Tester's route: T pinned to its own certificate and visited in the tab, then T presents A's certificate.
                async Task<string?> PinnedThenSwapped()
                {
                    var tSrv = TestWeb.Start(certQ); var tPort = tSrv.Port; var tHp = $"127.0.0.1:{tPort}"; TestWeb? tSrv2 = null;
                    Portals.Trust(tHp, TlsPin.Sha256(certQ), "dcx-selftest-q");
                    try
                    {
                        if (await FreshA("") is { } bad) return bad;
                        if (!await NavTo($"https://{tHp}/") || !await Until(() => v.Security == WebSecurity.Pinned && v.BoundHostPort == tHp, 6000)) return $"T (its own pin) not pinned: {v.Security}, bound to {v.BoundHostPort}";
                        await Settle(400);
                        tSrv.Dispose(); tSrv2 = TestWeb.Start(certB, tPort); await Settle(300);
                        await NavTo($"https://{tHp}/again"); await Settle(700);
                        var fill = FillOn($"https://{tHp}/");
                        string seenT; lock (tSrv2.Requests) seenT = string.Join(", ", tSrv2.Requests);
                        return Hits(tSrv2) == 0 && Safe(v.Security) && fill != null ? null : $"T pinned and visited, then presenting A's certificate: its server saw [{seenT}], chip {v.Security}, fill {(fill == null ? "allowed" : "refused")}";
                    }
                    finally { tSrv.Dispose(); tSrv2?.Dispose(); Portals.Forget(tHp); }
                }
                // Re-pin and revoke: the view bound to that host:port is closed; the fresh one refuses, and nothing is sent.
                async Task<string?> PinChanges()
                {
                    var rSrv = TestWeb.Start(certQ); var rHp = $"127.0.0.1:{rSrv.Port}";
                    Portals.Trust(rHp, TlsPin.Sha256(certQ), "dcx-selftest-q");
                    try
                    {
                        if (await FreshA("") is { } bad) return bad;
                        if (!await NavTo($"https://{rHp}/") || !await Until(() => v.Security == WebSecurity.Pinned && v.BoundHostPort == rHp, 6000)) return $"R not pinned in its own view: {v.Security}, bound to {v.BoundHostPort}";
                        await Settle(400);
                        var bound1 = v; int n0 = Hits(rSrv);
                        Portals.Trust(rHp, TlsPin.Sha256(certY), "dcx-selftest-y");
                        if (!await Until(() => bound1.IsDisposedForTest && !ReferenceEquals(v, bound1), 8000)) return "re-pinning R didn't close its view";
                        // ADR-132 (2026-11-29): R's view ran in R's own pin profile, which goes with the old pin.
                        bool Deleted(string prof) { lock (BrowserView.DeletedProfiles) return BrowserView.DeletedProfiles.Contains(prof); }
                        if (!Portals.IsPinProfile(bound1.ProfileName)) return $"R's bound view ran in '{bound1.ProfileName}', not a pin profile";
                        if (!await Until(() => Deleted(bound1.ProfileName), 5000)) { string dl; lock (BrowserView.DeletedProfiles) dl = string.Join("; ", BrowserView.DeletedProfiles); return $"re-pinning R didn't delete its old profile ({bound1.ProfileName}; deletions: {dl})"; }
                        await Until(() => v.RefusedCert?.HostPort == rHp, 6000); await Settle(500);
                        if (Hits(rSrv) != n0 || !Safe(v.Security)) return $"after re-pinning R to another certificate: its server saw {Hits(rSrv) - n0} request(s), chip {v.Security}";
                        Portals.Trust(rHp, TlsPin.Sha256(certQ), "dcx-selftest-q");
                        if (!await Until(() => v.BoundHostPort == rHp && v.Security == WebSecurity.Pinned, 8000)) return $"R pinned back: {v.Security}, bound to {v.BoundHostPort}";
                        await Settle(400);
                        var bound2 = v; n0 = Hits(rSrv);
                        Portals.Forget(rHp);
                        if (!await Until(() => bound2.IsDisposedForTest && !ReferenceEquals(v, bound2) && v.BoundHostPort == null, 8000)) return "revoking R didn't close its view";
                        if (bound2.ProfileName == bound1.ProfileName) return "pinning R back reused the deleted profile";
                        if (!await Until(() => Deleted(bound2.ProfileName), 5000)) return $"revoking R didn't delete its profile ({bound2.ProfileName})";
                        await Until(() => v.RefusedCert?.HostPort == rHp, 6000); await Settle(500);
                        if (Hits(rSrv) != n0 || !Safe(v.Security)) return $"after revoking R: its server saw {Hits(rSrv) - n0} request(s), chip {v.Security}";
                        return null;
                    }
                    finally { rSrv.Dispose(); Portals.Forget(rHp); }
                }
                // Trust pins only the certificate of the request refused for the address being opened, never an earlier one.
                async Task<string?> TrustBinding()
                {
                    using var certF2 = TestWeb.MakeCert("dcx-selftest-f2"); using var certG = TestWeb.MakeCert("dcx-selftest-g");
                    using var sF = TestWeb.Start(certF2); using var sG = TestWeb.Start(certG);
                    string fHp2 = $"127.0.0.1:{sF.Port}", gHp = $"127.0.0.1:{sG.Port}";
                    try
                    {
                        if (await FreshA("") is { } bad) return bad;
                        await NavTo($"https://{fHp2}/f");
                        if (!await Until(() => v.RefusedCert?.HostPort == fHp2, 6000)) return "F not refused";
                        await NavTo(b.Url); await Until(() => v.Security == WebSecurity.Pinned, 5000);
                        if (v.TrustRefused() || Portals.Pin(fHp2) != null) return "after leaving refused F for A, Trust still pinned something";
                        // The same general view: F refused, then a plain-HTTP page (no certificate event of its own). Trust has
                        // nothing to pin: F's refusal went with the navigation.
                        await NavTo($"https://{fHp2}/f"); await Until(() => v.RefusedCert?.HostPort == fHp2, 6000);
                        var gv = v;
                        await NavTo($"http://127.0.0.1:{srvP.Port}/plain"); await Settle(300);
                        if (!ReferenceEquals(v, gv)) return "the plain-HTTP page didn't open in the same general view";
                        if (v.TrustRefused() || Portals.Pin(fHp2) != null) return "on a plain-HTTP page after refused F (same view), Trust still pinned F";
                        await NavTo($"https://{fHp2}/f"); await Until(() => v.RefusedCert?.HostPort == fHp2, 6000);
                        await NavTo($"https://{gHp}/g");
                        if (!await Until(() => v.RefusedCert?.HostPort == gHp, 6000)) return "G not refused";
                        if (!v.TrustRefused()) return "trusting G refused";
                        if (Portals.Pin(fHp2) != null || Portals.Pin(gHp)?.Sha256 != TlsPin.Sha256(certG)) return $"Trust after F then G: F pinned {Portals.Pin(fHp2) != null}, G pin {Portals.Pin(gHp)?.Sha256?[..8] ?? "none"}";
                        if (!await Until(() => v.BoundHostPort == gHp && v.Security == WebSecurity.Pinned && (v.Core?.Source ?? "").Contains("/g"), 8000) || Hits(sF) != 0)
                            return $"after trusting G: bound to {v.BoundHostPort}, {v.Security} at {v.Core?.Source}; F's server saw {Hits(sF)}";
                        return null;
                    }
                    finally { Portals.Forget(fHp2); Portals.Forget(gHp); }
                }
                foreach (var fv in new[] { "", "nofav", "fav404" })
                {
                    var fvName = fv.Length == 0 ? "ordinary favicon" : fv == "nofav" ? "data: icon" : "404 icon";
                    foreach (var (cName, check) in new (string, Func<string, Task<string?>>)[] { ("top-level", TopLevel), ("sub-resources", s => SubResources(s)), ("form POST", CrossPost), ("redirects", Redirects) })
                    { Mark($"5: {cName} ({fv})");
                        if (await check(fv) is { } bad) throw new Exception($"ADR-132 {cName} ({fvName}): {bad}");
                    }
                }
                Mark("5: general view");
                if (await GeneralView() is { } gBad) throw new Exception("ADR-132 general view: " + gBad);
                Mark("5: session-shared and WebSockets");
                var sessionBad = await SessionShared(); var wsBad = await WebSockets();
                File.WriteAllText(Path.Combine(reportDir, "adr132-session.txt"), string.Join(Environment.NewLine, sessionEvidence) + Environment.NewLine);
                if (sessionBad != null) throw new Exception("ADR-132 session-wide allowance: " + sessionBad);
                if (wsBad != null) throw new Exception("ADR-132 WebSockets: " + wsBad);
                Mark("5: tester route");
                if (await PinnedThenSwapped() is { } tBad) throw new Exception("ADR-132 tester route: " + tBad);
                Mark("5: pin changes");
                if (await PinChanges() is { } rBad) throw new Exception("ADR-132 re-pin and revoke: " + rBad);
                Mark("5: trust binding");
                if (await TrustBinding() is { } trBad) throw new Exception("ADR-132 Trust binding: " + trBad);
                // Start-up clean-up: a pin profile folder no pin uses goes (links as links); A's live one and other profiles stay.
                {
                    var ebw = Path.Combine(WebHost.UserDataFolder, "EBWebView");
                    // Names (2026-11-29 review): the pin's random id and 8 hex of the base, nothing else (no host, no time); stable.
                    var pinA = Portals.Pin(hp) ?? throw new Exception("A isn't pinned for the clean-up check");
                    var nGeneral = Portals.PinProfileFor("dcx-general", pinA); var nLab = Portals.PinProfileFor("dcx-lab", pinA);
                    if (!System.Text.RegularExpressions.Regex.IsMatch(nGeneral, "^dcxpin-[0-9a-f]{16}-[0-9a-f]{8}$") || nGeneral.Contains("127") || nGeneral != Portals.PinProfileFor("dcx-general", pinA)
                        || nGeneral == nLab || nGeneral[..23] != nLab[..23] || Portals.IsPinProfile("dcx-pin-0123456789abcdef") || Portals.IsPinProfile("dcx-general"))
                        throw new Exception($"ADR-132 profile names: {nGeneral} / {nLab}");
                    var orphan = Path.Combine(ebw, "WV2Profile_dcxpin-0123456789abcdef-01234567");   // a pin that no longer exists
                    var unlisted = Path.Combine(ebw, $"WV2Profile_dcxpin-{pinA.ProfileId}-deadbeef");  // A's pin, from a base no saved bookmark has
                    var other = Path.Combine(ebw, "WV2Profile_dcx-selftest-keep");
                    Directory.CreateDirectory(Path.Combine(orphan, "Default")); File.WriteAllText(Path.Combine(orphan, "Default", "x"), "x"); Directory.CreateDirectory(other); Directory.CreateDirectory(unlisted);
                    try
                    {
                        var cleaned = BrowserView.CleanOrphanedPinProfiles(WebHost.UserDataFolder);
                        if (Directory.Exists(orphan) || !Directory.Exists(other) || !Directory.Exists(unlisted) || (Portals.IsPinProfile(v.ProfileName) && !Directory.Exists(Path.Combine(ebw, "WV2Profile_" + v.ProfileName))))
                            throw new Exception($"ADR-132 start-up clean-up: orphan {(Directory.Exists(orphan) ? "kept" : "removed")}, other profile {(Directory.Exists(other) ? "kept" : "removed")}, a current pin's profile from an unlisted base {(Directory.Exists(unlisted) ? "kept" : "removed")}, A's live profile {(Directory.Exists(Path.Combine(ebw, "WV2Profile_" + v.ProfileName)) ? "kept" : "removed")} ({cleaned} removed)");
                        sessionEvidence.Add($"start-up clean-up: {cleaned} unused pin profile folder(s) removed, A's live one and other profiles kept; profiles deleted on pin changes this run: {string.Join(", ", BrowserView.DeletedProfiles)}");
                    }
                    finally { try { Directory.Delete(other); } catch { } try { Directory.Delete(unlisted); } catch { } try { if (Directory.Exists(orphan)) Directory.Delete(orphan, true); } catch { } }
                }
                // Mutation tests: with one mechanism removed, its check fails (each switch is read only during the self-test).
                async Task<string?> Mutant(Func<Task<string?>> check, params string[] muts)
                {
                    BrowserView.MutationsForTest.Clear(); foreach (var m in muts) BrowserView.MutationsForTest.Add(m);
                    try { return await check(); } finally { BrowserView.MutationsForTest.Clear(); }
                }
                async Task MustFail(string mech, Func<Task<string?>> check, params string[] muts)
                {
                    var r = await Mutant(check, muts);
                    if (r == null) throw new Exception($"ADR-132 mutation: with {string.Join("+", muts)} ({mech}) removed, its check still passed");
                    mutResults.Add($"{string.Join("+", muts)} ({mech}) removed -> check failed: {r}");
                }
                Mark("5: mutations");
                // AlwaysAllow needs both the binding and the pin's own profile (2026-11-29): each single-layer mutation also turns
                // the profile check off, or the other layer still holds (shown by the shared-profile mutation on its own below).
                await MustFail("general views Cancel every certificate error (with the per-pin profile check off)", GeneralView, "general-allow", "shared-profile");
                await MustFail("a browser profile per pinned host:port (an open general tab never shares A's allowance)", SessionShared, "shared-profile");
                await MustFail("cross-port sub-resources refused before sending", () => SubResources(""), "no-crossport");
                if (await Mutant(() => SubResources("", onlyQ: true), "no-crossport") is { } qBad) throw new Exception("ADR-132: with the cross-port filter off, the bound view's pin check alone didn't hold for Q: " + qBad);
                await MustFail("AlwaysAllow only for the bound host:port (with the per-pin profile check off)", () => SubResources("", onlyQ: true), "no-crossport", "bound-any", "shared-profile");
                await MustFail("a page moving to another host:port opens in its own view", () => TopLevel(""), "no-route");
                await MustFail("a non-GET is never sent", () => CrossPost(""), "send-post");
                await MustFail("a non-GET is never converted", () => CrossPost(""), "post-as-get");
                await MustFail("a redirect to another host:port is not followed", () => Redirects(""), "no-redirect-check");
                await MustFail("a new navigation drops the earlier refusal (Trust pins only the refused address's certificate)", TrustBinding, "keep-refusal");
                nofavSeen = string.Join("; ", mutResults);
                }
                finally { BrowserView.MutationsForTest.Clear(); Portals.Forget(pxHp); Portals.Forget(qHp); Portals.Forget(pbHp); }
                if (!await NavTo(b.Url) || !await Until(() => v.Security == WebSecurity.Pinned, 6000)) throw new Exception($"pinned A after the ADR-132 checks: {v.Security}");
                File.WriteAllText(Path.Combine(reportDir, "adr132-mutations.txt"), "ADR-132/133 mutation tests: each line is one safety mechanism switched off and the failure its check reported." + Environment.NewLine + string.Join(Environment.NewLine, mutResults) + Environment.NewLine + "ADR-133 proof mutations (each injected case then showed Pinned): " + string.Join(", ", proofMut) + Environment.NewLine);
                ok($"portal security chip (0.6.55): claims security only for a document that arrived (a 404 over the pinned certificate stays pinned; nothing listening, a closed connection and no answer show no lock; a cut-short answer from another host with an untrusted certificate shows {cutState}; the pinned certificate on another port of the same host shows {otherState} and is refused for that port (by {bPath}); an address over 2048 characters from a page script never shows a lock or allows fill; ADR-133: a positive proof binds the pinned page's certificate, and a mismatched loaderId, issuer or validity, a missing security event, no report within 5 s, or a late event from another page leave it unverified (mutations caught: {string.Join(", ", proofMut)} removed, each case passed); a 2,100-character address still verifies and an 8,300-character one is never opened (page, bar and fill stay put); ADR-132, counted at the servers in three favicon variants (ordinary, data:, 404): a port pinned to another certificate presenting A's, and an unpinned one, receive 0 requests opened from A, and 0 from A's iframe, img, script, stylesheet and fetch (a correctly pinned other port too); a form POST with a cookie set on A reaches neither B2 nor its own view (never sent, never converted); 302 and 307 redirects to another host:port are not followed; a pinned host:port runs in a browser profile of its own, so a general tab already open while A is trusted reaches no other port (iframe, img, script, stylesheet, fetch, WebSocket: 0), a pin change deletes the old profile and unused ones go at start-up; the pinned page's own secure WebSockets to other ports (page, frame, dedicated worker) are recorded (known limitation; adr132-session.txt) and its own port's still works; the tester's route (T pinned, visited, then presenting A's certificate) gets 0; re-pin and revoke close the bound view; Trust pins only the refused address's certificate; each mechanism removed makes its check fail ({mutResults.Count} mutations); sign-in fills only over Secure or Pinned HTTPS or plain HTTP after asking, and is refused on the bookmark's origin after a failed load (FillSignInAsync: {fillNone}, no confirmation)");

                // Forget: the next visit asks again (the browser session's acceptance is cleared too).
                Portals.Forget(hp);
                await BrowserView.ClearAcceptedAsync();
                v.Go(b.Url + "again");
                if (!await Until(() => v.RefusedCert is { Decision: TlsDecision.NeedsTrust })) throw new Exception("forgotten certificate still accepted");
                var raw = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(SecureStore.DataDir, "data.dcx")));
                if (raw.Contains(hp)) throw new Exception("pins in plaintext");
                snap(main, Path.Combine(shots, "portal-untrusted.png"));
                main.CloseTab(v.Tab!);
                ok("self-signed HTTPS (local test server): refused with its SHA-256 shown, “Trust this certificate” pins it per host:port and the page loads as “pinned”; a different certificate on the same host:port is refused as CERTIFICATE CHANGED (replacing asks to type host:port); Forget makes the next visit ask again; pins encrypted in data.dcx" + retried);
            }
            catch (Exception ex) { fail("portal certificates (TOFU)", ex); }
            finally { Dialogs.ConfirmForTests = confirmWas; BrowserView.ReplacedForTest = null; }

            // ---- 5b. 0.6.46 incognito: InPrivate, a profile per tab, nothing shared or kept -----------------------------
            try
            {
                s.PortalOpenIn = "tab";
                var i1 = PortalUi.OpenIncognito($"http://127.0.0.1:{http!.Port}/") ?? throw new Exception("not opened");
                if (!await Until(() => i1.Core != null || i1.InitError != null)) throw new Exception("browser did not start");
                if (i1.InitError != null) throw new Exception("init: " + i1.InitError);
                await Until(() => i1.Core!.DocumentTitle == "DCX portal test");
                if (i1.Core!.DocumentTitle != "DCX portal test") throw new Exception("page not loaded: " + i1.Core.Source);
                if (!i1.Incognito || !i1.Core.Profile.IsInPrivateModeEnabled || !i1.ProfileName.StartsWith("incognito-")) throw new Exception("not InPrivate: " + i1.Core.Profile.ProfileName);
                if (i1.Core.Profile.IsPasswordAutosaveEnabled || i1.Core.Profile.IsGeneralAutofillEnabled) throw new Exception("password save / autofill on");
                if (!(i1.Tab?.Header as string ?? "").StartsWith("🕶")) throw new Exception("tab title " + i1.Tab?.Header);
                if (Portals.Find(i1.Bookmark.Id) != null) throw new Exception("an incognito tab was saved as a portal");
                await i1.Core.ExecuteScriptAsync("document.cookie='dcxinc=1; path=/'; localStorage.setItem('dcxinc','1')");
                var i2 = PortalUi.OpenIncognito($"http://127.0.0.1:{http!.Port}/") ?? throw new Exception("second not opened");
                if (!await Until(() => i2.Core != null || i2.InitError != null) || i2.Core == null) throw new Exception("second did not start");
                await Until(() => i2.Core!.DocumentTitle == "DCX portal test");
                if (i2.ProfileName == i1.ProfileName) throw new Exception("two incognito tabs share a profile");
                var seen = await i2.Core.ExecuteScriptAsync("document.cookie + '|' + (localStorage.getItem('dcxinc') || '')");
                if (seen.Contains("dcxinc") || seen.Contains("1")) throw new Exception("the second tab sees the first's cookie / storage: " + seen);
                main.CloseTab(i1.Tab!); main.CloseTab(i2.Tab!);
                await Settle(300);
                if (BrowserView.Live.Contains(i1) || BrowserView.Live.Contains(i2)) throw new Exception("closed incognito tabs still running");
                ok("incognito portal (0.6.46): InPrivate in a profile of its own per tab (🕶 tab, no password saving or autofill, never saved as a portal); a second incognito tab doesn't see the first's cookie or storage; closing them closes their browsers");
            }
            catch (Exception ex) { fail("incognito portal", ex); }

            // ---- 6. offline mode: an external portal is refused before any connection ---------------------------------
            try
            {
                Offline.Set(true);
                int blockedBefore = Offline.BlockedTotal;
                var ext = new PortalBookmark { Title = "External (TEST-NET)", Url = "https://203.0.113.10/" };
                int tabs = main.Panes.AllTabs.Count();
                if (PortalUi.Open(ext) != null) throw new Exception("external portal opened while offline");
                await Settle(600);
                var v = view ?? throw new Exception("no open tab");
                v.Go("https://203.0.113.11/");
                await Settle(800);
                if ((v.Core?.Source ?? "").Contains("203.0.113")) throw new Exception("navigated while offline");
                if (Offline.BlockedTotal < blockedBefore + 2) throw new Exception($"blocks {Offline.BlockedTotal - blockedBefore}");
                if (main.Panes.AllTabs.Count() != tabs) throw new Exception("a tab opened for the refused portal");
                Offline.Set(false);
                ok("portal browser in offline mode: opening an external (TEST-NET) portal and navigating a tab to one are both refused before connecting, and listed as blocked");
            }
            catch (Exception ex) { fail("portal browser offline", ex); }
            finally { Offline.Set(offlineWas); }

            // ---- 7. Privacy report and the screens ----------------------------------------------------------------
            try
            {
                if (!PrivacyReport.PostureItems().Any(p => p.Name == "Portal browser" && p.Value.StartsWith("ON"))) throw new Exception("no posture row");
                if (!PrivacyReport.Endpoints().Any(e => e.Service.StartsWith("Portal browser"))) throw new Exception("no endpoint row");
                main.Navigate("portals"); await Settle(600);
                if (PortalsView.Current == null) throw new Exception("Portals screen not open");
                snap(main, Path.Combine(shots, "portals.png"));
                main.Navigate("addons"); await Settle(400);
                snap(main, Path.Combine(shots, "addons-portal-browser.png"));
                ok("portal browser in Privacy & network (posture + saved portals by network class); Portals and Add-ons screens rendered (portals.png, addons-portal-browser.png)");
            }
            catch (Exception ex) { fail("portal browser screens", ex); }

            // ---- 8. a changed add-on file turns the browser off -----------------------------------------------------
            try
            {
                if (addon == null) throw new Exception("no add-on");
                File.AppendAllText(Path.Combine(addon.Folder, "browser.json"), " ");
                if (PortalBrowser.Pack(addon) != null || addon.Enabled || PortalBrowser.Enabled) throw new Exception("tampered add-on still on");
                await Settle(300);
                if (main.NavKeys.Contains("portals") || PortalUi.HostMenu(host!) != null) throw new Exception("Portals still offered");
                ok("portal browser add-on: a changed file disables it (“files changed after install”), Portals leaves the sidebar and hosts lose Open web UI");
            }
            catch (Exception ex) { fail("portal browser tamper", ex); }
        }
        finally
        {
            foreach (var v in BrowserView.Live.ToList()) { try { if (v.Tab != null) main.CloseTab(v.Tab); else v.Dispose(); } catch { } }
            foreach (var b in addedBookmarks) Portals.All.RemoveAll(x => x.Id == b.Id);
            Portals.All.RemoveAll(x => x.Title.EndsWith("(self-test)"));
            AppData.Current.WebPins.RemoveAll(p => p.HostPort.StartsWith("127.0.0.1:"));
            AppData.Current.PortalPopupSites.RemoveAll(p => p.Contains("://127.0.0.1:"));
            AppData.Current.PortalMutedSites.RemoveAll(p => p.Contains("://127.0.0.1:"));
            if (host != null) AppData.Current.Hosts.RemoveAll(h => h.Id == host.Id);
            if (cred != null) AppData.Current.Credentials.RemoveAll(c => c.Id == cred.Id);
            AppData.Save();
            if (AddonPackages.Find("com.darkcipher.portal-browser") is { } a) AddonPackages.Remove(a);
            s.PortalOpenIn = openInWas; s.PortalDownloadFolder = folderWas; AppSettings.Save();
            PortalBrowser.SetBuiltIn(builtInWas);
            Dialogs.ConfirmForTests = confirmWas;
            http?.Dispose(); https?.Dispose(); certA?.Dispose(); certB?.Dispose();
            try { main.Navigate("dashboard"); } catch { }
        }
    }
}

/// <summary>A tiny loopback web server for the portal tests (HTTP, or HTTPS with a given certificate). 127.0.0.1 only.</summary>
internal sealed class TestWeb : IDisposable
{
    private readonly TcpListener _l;
    private readonly X509Certificate2? _cert;
    private readonly CancellationTokenSource _cts = new();
    public int Port { get; }
    /// <summary>The last failed request or TLS handshake (for a test's failure message).</summary>
    public string? LastError { get; private set; }
    /// <summary>TCP connections accepted so far (did the browser reach the server at all?).</summary>
    public int Connections => Volatile.Read(ref _connections);
    /// <summary>The method and path of the last request ("GET /", "POST /posted").</summary>
    public string? LastRequest { get; private set; }
    /// <summary>Every request's method and path, in order.</summary>
    public readonly List<string> Requests = new();
    private int _connections;

    private TestWeb(X509Certificate2? cert, int port)
    {
        _cert = cert;
        _l = new TcpListener(IPAddress.Loopback, port);
        _l.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _l.Start();
        Port = ((IPEndPoint)_l.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }

    public static TestWeb Start(X509Certificate2? cert, int port = 0) => new(cert, port);

    public static X509Certificate2 MakeCert(string cn)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={cn}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var c = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(7));
        // SChannel needs a key it can open: round-trip through PFX (the temporary key goes with the certificate's Dispose).
        return X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _l.AcceptTcpClientAsync(_cts.Token); } catch { return; }
            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => Serve(c));
        }
    }

    private async Task Serve(TcpClient c)
    {
        using (c)
        {
            try
            {
                Stream st = c.GetStream();
                if (_cert != null)
                {
                    var ssl = new SslStream(st, false);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _cert, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, _cts.Token);
                    st = ssl;
                }
                var buf = new byte[16384]; int n = 0;
                while (n < buf.Length)
                {
                    int r = await st.ReadAsync(buf.AsMemory(n), _cts.Token);
                    if (r == 0) return;
                    n += r;
                    if (Encoding.ASCII.GetString(buf, 0, n).Contains("\r\n\r\n")) break;
                }
                var line = Encoding.ASCII.GetString(buf, 0, n).Split("\r\n")[0].Split(' ');
                LastRequest = string.Join(' ', line.Take(2));
                lock (Requests) Requests.Add(LastRequest);
                var path = line.Length > 1 ? line[1] : "/";
                var (type, body, extra) = Route(path.Split('?')[0]);
                var bytes = Encoding.UTF8.GetBytes(body);
                var p0 = path.Split('?')[0];
                var status = p0 == "/missing" ? "404 Not Found" : p0.StartsWith("/redir/") ? "302 Found" : p0.StartsWith("/redir307/") ? "307 Temporary Redirect" : "200 OK";
                var head = $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n{extra}\r\n";
                await st.WriteAsync(Encoding.ASCII.GetBytes(head), _cts.Token);
                await st.WriteAsync(bytes, _cts.Token);
                await st.FlushAsync(_cts.Token);
            }
            catch (Exception ex) { LastError = ex.GetType().Name + ": " + ex.Message; /* refused handshakes and aborted requests are expected */ }
        }
    }

    private static (string Type, string Body, string Extra) Route(string path) => path switch
    {
        "/popup" => ("text/html; charset=utf-8", "<!doctype html><title>DCX popup</title><p>popup</p>", ""),
        // ADR-132: /sw/<port>.js, a service worker that opens a secure WebSocket to that port of 127.0.0.1.
        _ when path.StartsWith("/sw/") && path.EndsWith(".js") => ("text/javascript", $"try{{new WebSocket('wss://127.0.0.1:{path[4..^3]}/ws-sw')}}catch(e){{}}", ""),
        // 0.6.38: a page that plays a tone on go() or a click on its button (the test mutes it first).
        "/sound" => ("text/html; charset=utf-8", """
            <!doctype html><title>DCX sound</title>
            <button id=b onclick="go()" style="position:fixed;left:0;top:0;width:200px;height:100px">Play</button>
            <script>let ctx;function go(){if(!ctx){ctx=new AudioContext();const o=ctx.createOscillator(),g=ctx.createGain();g.gain.value=0.02;o.connect(g).connect(ctx.destination);o.start();}ctx.resume();}</script>
            """, ""),
        "/login" => ("text/html; charset=utf-8", "<!doctype html><title>DCX login</title><form><input type=text id=u name=u><input type=password id=p name=p><button>Sign in</button></form>", ""),
        // 0.6.20: a sign-in in steps (user name, then password, then a code, as Synology DSM asks), one inside a shadow
        // root, and a page with no form at all.
        "/login2" => ("text/html; charset=utf-8", """
            <!doctype html><title>DCX login 2</title>
            <div id=s1><input type=text name=username id=un placeholder="Username"><button id=next type=button onclick="s1.style.display='none';s2.style.display='block'">Next</button></div>
            <div id=s2 style="display:none"><input type=password id=p2><button id=go type=button onclick="s2.style.display='none';s3.style.display='block'">Sign in</button></div>
            <div id=s3 style="display:none"><input type=text id=otp autocomplete=one-time-code inputmode=numeric placeholder="Enter verification code"></div>
            """, ""),
        "/shadow" => ("text/html; charset=utf-8", "<!doctype html><title>DCX shadow</title><div id=host></div><script>const r=document.getElementById('host').attachShadow({mode:'open'});r.innerHTML='<input type=email id=su><input type=password id=sp>';</script>", ""),
        "/noform" => ("text/html; charset=utf-8", "<!doctype html><title>DCX no form</title><p>Sign in with the app.</p>", ""),
        "/file.txt" => ("text/plain", "dcx-download-ok", "Content-Disposition: attachment; filename=\"report.txt\"\r\n"),
        // ADR-132 favicon variants of the test page: a data: icon (nothing fetched) and an icon that is a 404.
        "/nofav" => ("text/html; charset=utf-8", "<!doctype html><title>DCX portal test</title><link rel=\"icon\" href=\"data:,\"><h1>ok</h1>", ""),
        "/fav404" => ("text/html; charset=utf-8", "<!doctype html><title>DCX portal test</title><link rel=\"icon\" href=\"/missing\"><h1>ok</h1>", ""),
        // /redir/<port>/... and /redir307/<port>/...: a redirect to /target on that port of 127.0.0.1.
        _ when path.StartsWith("/redir/") || path.StartsWith("/redir307/") => ("text/plain", "", $"Location: https://127.0.0.1:{path.Split('/')[2]}/target\r\n"),
        "/favicon.ico" => ("text/plain", "", ""),
        _ => ("text/html; charset=utf-8", "<!doctype html><title>DCX portal test</title><h1>ok</h1>", ""),
    };

    public void Dispose()
    {
        _cts.Cancel();
        try { _l.Stop(); } catch { }
    }
}
