using System.IO;
using DcxManager.Services;

namespace DcxManager.Addons;

/// <summary>Deletes an add-on's folders. A program add-on that has just exited (or the virus scanner looking at its new
/// files) can still hold a handle for a moment, so one Directory.Delete fails now and then and leaves an old version
/// behind; this retries for a short while and clears read-only attributes first.</summary>
public static class FolderDelete
{
    /// <summary>True when the folder is gone (or was never there). Never throws; the last error is logged.</summary>
    public static bool TryDelete(string folder, string what, int attempts = 8)
    {
        for (var i = 1; ; i++)
        {
            try
            {
                if (!Directory.Exists(folder)) return true;
                // Never into a junction or symbolic link (2026-11-28 review): an add-on's data folder is writable at Low, so a
                // link planted there would otherwise have this Medium process clear read-only on whatever it points at. The
                // delete below removes such a link, not its target.
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) { Directory.Delete(folder); return true; }
                foreach (var f in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
                {
                    var attr = File.GetAttributes(f);
                    if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(f, attr & ~FileAttributes.ReadOnly);
                }
                Directory.Delete(folder, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i >= attempts) { Log.Write(what, ex); return false; }
                Thread.Sleep(50 * i);   // 50 ms, 100 ms, … about 1.4 s in all
            }
        }
    }

    /// <summary>Removes every version folder of <paramref name="addonFolder"/> except <paramref name="keep"/>: the old
    /// version after an update, and any left behind by an earlier update that could not delete it.</summary>
    public static void RemoveOtherVersions(string addonFolder, string keep, string what)
    {
        string[] dirs;
        try { dirs = Directory.Exists(addonFolder) ? Directory.GetDirectories(addonFolder) : []; }
        catch (Exception ex) { Log.Write(what, ex); return; }
        foreach (var d in dirs)
            if (!Path.GetFullPath(d).TrimEnd('\\').Equals(Path.GetFullPath(keep).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                TryDelete(d, what);
    }
}
