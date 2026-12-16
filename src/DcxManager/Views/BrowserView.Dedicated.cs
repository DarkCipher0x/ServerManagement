using System.IO;
using System.Windows;
using DcxManager.Browser;
using DcxManager.Services;
using Microsoft.Web.WebView2.Core;

namespace DcxManager.Views;

/// <summary>
/// ADR-132 (0.6.55): a self-signed pin is enforced before any request. WebView2 remembers an AlwaysAllow per host and
/// certificate, not per port, and (measured 2026-11-28) for the whole browser profile, not per view. So a view bound to a
/// pinned host:port runs in a profile of that pin's own (DarkCipher0x, 2026-11-29; Portals.PinProfileFor), AlwaysAllow is returned
/// only there and only for the pinned certificate, and no other tab shares it (measured: 0 requests). What remains: the
/// pinned page's own secure WebSockets to another port presenting the same certificate (see below). Every other view answers every
/// certificate error with Cancel (the refusal page offers Trust). A bound view never sends a request (a WebSocket excepted: it passes no WebResourceRequested) to another port of
/// its host (refused before sending), and its page never moves to another host:port inside it: a GET opens in a fresh view
/// of the right kind in the same tab; any other method is refused and never sent or converted. Late signals (the chip,
/// the ADR-133 proof, certificate events from favicons or sub-resources) are never counted as protection.
/// </summary>
public sealed partial class BrowserView
{
    /// <summary>The one host:port this view may accept a self-signed certificate for (its pin), or null (a general view).</summary>
    public string? BoundHostPort { get; private set; }

    /// <summary>Self-test: called when a view is replaced by a fresh one in the same tab (old, new).</summary>
    internal static Action<BrowserView, BrowserView>? ReplacedForTest { get; set; }

    /// <summary>Self-test: requests this view answered itself instead of sending (cross-port, or a page moving away).</summary>
    internal int RefusedBeforeSending { get; private set; }
    /// <summary>When the last top-level navigation finished (self-test).</summary>
    internal DateTime LastNavigationDone { get; private set; }
    /// <summary>This view is handing its page to a fresh view (self-test waits for that one).</summary>
    internal bool RoutingAway { get; private set; }

    private static BrowserView? _trusting;

    /// <summary>Self-test only: each switch removes one safety mechanism, so the self-test can show that its check fails
    /// without it (ADR-132 mutation tests). Read only while the self-test runs.</summary>
    internal static readonly HashSet<string> MutationsForTest = new(StringComparer.Ordinal);
    private static bool Mutated(string m) => MutationsForTest.Count > 0 && SelfTest.Running && MutationsForTest.Contains(m);
    /// <summary>Self-test: this view was closed (replaced or its tab closed).</summary>
    internal bool IsDisposedForTest => _disposed;

    /// <summary>The host:port a redirect would take this view's page to when that isn't this view's (a bound view: any
    /// other host:port; a general view: a pinned one), else null.</summary>
    private string? RedirectLeaves(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return null;
        var hp = Portals.HostPort(u);
        if (BoundHostPort is { } b) return string.Equals(hp, b, StringComparison.OrdinalIgnoreCase) && u.Scheme == Uri.UriSchemeHttps ? null : hp;
        return BindingFor(url) != null ? hp : null;
    }

    static BrowserView() { Portals.PinChanged += OnPinChanged; }

    private static string HostOf(string hostPort) => hostPort[..Math.Max(0, hostPort.LastIndexOf(':'))];

    /// <summary>The binding for an address: its host:port when it is https and has a pin, else none.</summary>
    internal static string? BindingFor(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && Portals.Pin(Portals.HostPort(u)) != null ? Portals.HostPort(u) : null;

    /// <summary>A pin was added, replaced or removed: every view bound to that host:port is replaced by a fresh one (its
    /// remembered AlwaysAllow goes with it).</summary>
    private static void OnPinChanged(string hostPort)
    {
        var targets = Live.Where(v => !v._disposed && v != _trusting && string.Equals(v.BoundHostPort, hostPort, StringComparison.OrdinalIgnoreCase)).ToList();
        if (targets.Count > 0) Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            // The old pin's profile (2026-11-29): a new pin is a new profile, and the old one, with its certificate allowance
            // and sign-in, is deleted once nothing else may use it: deleted while these views still hold it (WebView2 closes
            // them; a profile taken from a closed view can't be deleted any more), then they are replaced.
            var old = targets.Where(v => !v._disposed && v.Core != null).Select(v => (Name: v.ProfileName, Profile: v.Core!.Profile)).ToList();
            var urls = targets.Where(v => !v._disposed).Select(v => (View: v, Url: v.CurrentUrl)).ToList();   // read before the delete closes them
            DeleteUnusedPinProfiles(old, targets);
            foreach (var (v, url) in urls) if (!v._disposed) v.ReplaceWith(url, BindingFor(url));
        });
    }


    /// <summary>Deletes each pin profile (a saved one, or an incognito tab's) that no current pin uses and no open view
    /// other than <paramref name="leaving"/> (about to be replaced) runs in.</summary>
    private static void DeleteUnusedPinProfiles(IEnumerable<(string Name, CoreWebView2Profile Profile)> profiles, IReadOnlyCollection<BrowserView> leaving)
    {
        foreach (var (name, profile) in profiles.DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!Portals.IsPinProfile(name) || Portals.PinProfileInUse(name)
                || Live.Any(v => !v._disposed && !leaving.Contains(v) && string.Equals(v.ProfileName, name, StringComparison.OrdinalIgnoreCase))) continue;
            try { profile.Delete(); Evidence(DeletedProfiles, name); AuditLog.Write("app", "browser", "pinned portal profile deleted", name); }
            catch (Exception ex) { Evidence(DeletedProfiles, $"not deleted {name}: {ex.GetType().Name} {ex.Message.Split('\n')[0]}"); App.Log("Portal: pin profile delete (removed at the next start)", ex); }
        }
    }

    /// <summary>A fresh view (empty certificate memory) in this tab, opening <paramref name="url"/> with a GET.</summary>
    internal BrowserView ReplaceWith(string url, string? bound)
    {
        var nv = new BrowserView(Bookmark, url, ProfileBase, popup: false, incognito: Incognito, bound: bound);   // its profile follows the binding
        if (Tab != null) { nv.Tab = Tab; Tab.Content = nv; }
        AuditLog.Write("app", "browser", "portal view replaced", $"{(bound != null ? "bound to " + bound : "general")}: {Portals.Display(url)}");
        if (SelfTest.Running) ReplacedForTest?.Invoke(this, nv);
        Dispose();
        return nv;
    }

    private void StartRouting(CoreWebView2 core) => core.WebResourceRequested += OnRoute;   // the * filter: WebHost.GuardOffline

    // ---- 2026-11-29: what a pin profile can't hold apart ------------------------------------------------------------
    // The pinned page's own profile holds its allowance (host + certificate, any port), and a WebSocket passes no
    // WebResourceRequested, so a secure WebSocket from the pinned page itself, a frame in it or a dedicated worker can
    // reach another port of its host that presents the same certificate (docs/SECURITY.md, known limitations: only a
    // server holding that certificate's key, reached by the pinned page itself). A DevTools guard
    // (Network.setBlockedURLs with urlPatterns, given to every auto-attached worker) was built and measured on WebView2
    // runtime 158: it blocked none of them, so it was removed rather than kept as a control that does nothing.

    /// <summary>Profiles WebView2 was asked to delete this run, and pin folders removed at start-up (self-test evidence).</summary>
    internal static readonly List<string> DeletedProfiles = new();
    /// <summary>Self-test evidence lists: filled only while the self-test runs, at most 200 entries each.</summary>
    private static void Evidence(List<string> list, string item) { if (!SelfTest.Running) return; lock (list) if (list.Count < 200) list.Add(item); }


    private static Task? _cleanUp;

    /// <summary>The start-up clean-up, once per run: every portal view awaits the same task before its browser view starts
    /// (2026-11-29 review: only the first one waited). What to keep is read on the UI thread, here.</summary>
    internal static Task CleanUpOnceAsync()
    {
        if (_cleanUp != null) return _cleanUp;
        var pinIds = AppData.Current.WebPins.Select(p => p.ProfileId).Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
        var live = Live.Where(v => !v._disposed).Select(v => v.ProfileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var udf = WebHost.UserDataFolder;
        return _cleanUp = Task.Run(() => CleanOrphanedPinProfiles(udf, pinIds, live));
    }

    /// <summary><see cref="CleanOrphanedPinProfiles(string, ISet{string}, ISet{string})"/> with what to keep read now (self-test).</summary>
    internal static int CleanOrphanedPinProfiles(string userDataFolder) =>
        CleanOrphanedPinProfiles(userDataFolder, AppData.Current.WebPins.Select(p => p.ProfileId).Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal),
            Live.Where(v => !v._disposed).Select(v => v.ProfileName).ToHashSet(StringComparer.OrdinalIgnoreCase));

    /// <summary>Pin profile folders whose pin no longer exists (its id is in the name), and incognito tabs' pin profiles from
    /// earlier runs, are deleted unless a view uses them. Links are removed as links. Returns how many went.</summary>
    internal static int CleanOrphanedPinProfiles(string userDataFolder, ISet<string> pinIds, ISet<string> liveProfiles)
    {
        var root = Path.Combine(userDataFolder, "EBWebView");
        if (!Directory.Exists(root)) return 0;
        int n = 0;
        foreach (var d in Directory.GetDirectories(root, "WV2Profile_*"))
        {
            var name = Path.GetFileName(d)["WV2Profile_".Length..];
            if (!Portals.IsPinProfile(name, out var id) || liveProfiles.Contains(name)) continue;
            if (!name.StartsWith("incognito-", StringComparison.Ordinal) && pinIds.Contains(id)) continue;   // its pin still exists
            try
            {
                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) Directory.Delete(d); else Directory.Delete(d, true);
                n++;
                Evidence(DeletedProfiles, name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { App.Log("Portal: old pin profile not removed (next start)", ex); }
        }
        if (n > 0) AuditLog.Write("app", "browser", "old pinned portal profiles removed", n.ToString());
        return n;
    }

    private void OnRoute(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (_disposed || e.Response != null || !Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return;
        var hp = Portals.HostPort(u);
        bool mainFrame = e.ResourceContext == CoreWebView2WebResourceContext.Document && SameAddress(e.Request.Uri, _attempted);
        if (BoundHostPort is { } bound)
        {
            if (string.Equals(hp, bound, StringComparison.OrdinalIgnoreCase) && u.Scheme == Uri.UriSchemeHttps) return;   // its own host:port: the pin decides
            if (!mainFrame)
            {
                // Another port of the same host would ride this view's allowance: never sent.
                if (!Mutated("no-crossport") && string.Equals(HostOf(hp), HostOf(bound), StringComparison.OrdinalIgnoreCase)) { Refuse(e, 403, null); App.Log("Portal: refused before sending", new InvalidOperationException($"{e.ResourceContext} {Portals.Display(e.Request.Uri)} from a view bound to {bound}")); }
                return;
            }
            if (!Mutated("no-route")) Route(e, u, hp);
            return;
        }
        if (mainFrame && !Mutated("no-route") && BindingFor(e.Request.Uri) != null) Route(e, u, hp);   // a pinned host:port opens in its own view
    }

    /// <summary>The page itself would move to a host:port this view isn't for: a GET opens in a fresh view of the right
    /// kind (same tab); any other method is refused, never sent and never turned into a GET.</summary>
    private void Route(CoreWebView2WebResourceRequestedEventArgs e, Uri u, string hp)
    {
        var url = e.Request.Uri;
        if (!string.Equals(e.Request.Method, "GET", StringComparison.OrdinalIgnoreCase) && !Mutated("post-as-get"))
        {
            if (Mutated("send-post")) return;
            Refuse(e, 403, $"<p>This page tried to send a form ({System.Net.WebUtility.HtmlEncode(e.Request.Method)}) to <b>{System.Net.WebUtility.HtmlEncode(hp)}</b>, which has its own pinned or separate view. It was not sent.</p>");
            Banner($"\u26D4 A form to {hp} was not sent: that address opens in its own view. Open it there and send it again.", "Warn");
            return;
        }
        RoutingAway = true;
        Refuse(e, 200, $"<p>Opening <b>{System.Net.WebUtility.HtmlEncode(hp)}</b> in its own view\u2026</p>");
        var target = BindingFor(url);
        Dispatcher.BeginInvoke(() => { if (!_disposed) ReplaceWith(url, target); });
    }

    private void Refuse(CoreWebView2WebResourceRequestedEventArgs e, int status, string? body)
    {
        RefusedBeforeSending++;
        var html = body == null ? null : "<!doctype html><html><head><meta charset=\"utf-8\"><title>Not sent</title><link rel=\"icon\" href=\"data:,\"></head><body style=\"font-family:Segoe UI,sans-serif;margin:40px\">" + body + "</body></html>";
        e.Response = Core!.Environment.CreateWebResourceResponse(html == null ? null : new MemoryStream(System.Text.Encoding.UTF8.GetBytes(html)), status, status == 200 ? "OK" : "Forbidden", html == null ? "" : "Content-Type: text/html; charset=utf-8");
    }
}
