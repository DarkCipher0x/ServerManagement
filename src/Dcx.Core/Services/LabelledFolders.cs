using System.IO;

namespace DcxManager.Services;

/// <summary>
/// ADR-126 (2026-11 review, gap 1): every app-owned data folder gets the mandatory "no read up" label (<see cref="NoReadUp"/>)
/// at start-up, from this one list, so a Low-integrity add-on can neither read nor write it. Exceptions, which
/// Low-integrity code must read: the add-ons' own install folders (their programs run at Low) and the browser engine's
/// profile and web assets (its sandboxed helpers). The add-ons' data folders are under LocalLow, outside every root here.
/// </summary>
public static class LabelledFolders
{
    /// <summary>A labelled root. <c>Tree</c>: everything inside inherits the label. Otherwise (the cache) the root itself
    /// is labelled without passing it on, and each entry in it that isn't an exception gets its own label.</summary>
    public sealed record Root(string Path, bool Tree);

    /// <summary>The fixed list: the store (keyring, settings), the store's home (profiles, snapshots, the data pointer),
    /// the logs, and the cache (logs, caches, update staging, the share and temp folders).</summary>
    public static IReadOnlyList<Root> Roots(string dataDir, string homeDir, string logDir, string cacheDir) => new[]
    {
        new Root(dataDir, true), new Root(homeDir, true), new Root(logDir, true), new Root(cacheDir, false),
    };

    /// <summary>Entries of the cache that Low-integrity code must still read (see the class note).</summary>
    public static bool LowReadable(string name) =>
        name.Equals("addons", StringComparison.OrdinalIgnoreCase) || name.StartsWith("WebView2", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("web-", StringComparison.OrdinalIgnoreCase) || name.Contains("-webview2", StringComparison.OrdinalIgnoreCase);

    /// <summary>The start-up pass; program add-ons wait for it before they run.</summary>
    public static Task Ready { get; private set; } = Task.CompletedTask;

    /// <summary>Starts the pass in the background (the first one walks the trees once; later starts only check labels).</summary>
    public static void StartAtLaunch(IReadOnlyList<Root> roots) => Ready = Task.Run(() => Apply(roots));

    /// <summary>Labels the roots. Returns why something couldn't be labelled (also in <see cref="NoReadUp.Failures"/>,
    /// logged and shown under Security &amp; privacy); never throws.</summary>
    public static List<string> Apply(IEnumerable<Root> roots)
    {
        var failed = new List<string>();
        void One(string path, bool tree)
        {
            try { if ((tree ? NoReadUp.Apply(path) : NoReadUp.ApplyRootOnly(path)) is { } why) failed.Add(why); }
            catch (Exception ex) { Log.Write("No read up (" + System.IO.Path.GetFileName(path) + ")", ex); failed.Add(ex.Message); }
        }
        foreach (var r in roots)
        {
            if (!Directory.Exists(r.Path)) continue;
            if (r.Tree) { One(r.Path, true); continue; }
            One(r.Path, false);
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(r.Path); }
            catch (Exception ex) { Log.Write("No read up (cache)", ex); failed.Add(ex.Message); continue; }
            foreach (var e in entries)
                if (!LowReadable(System.IO.Path.GetFileName(e))) One(e, Directory.Exists(e));
        }
        return failed;
    }
}
