using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;

namespace DcxManager.Services;

/// <summary>
/// Keeps Low-integrity processes out of the app's folders (2026-11 security review). Program add-ons run at Low integrity
/// (ADR-012) but as this Windows user, and Windows only stops a Low process from WRITING up by default: it could read the
/// store, the keyring and the private cache folders, and DPAPI unwraps a key for any process of the user. A mandatory label
/// "Medium, no read up / no write up / no execute up", inherited by everything in the folder, closes that: the app (Medium)
/// and the programs that read these files (OpenSSH, mstsc, the Bitwarden CLI, Claude Code) are unaffected.
/// <para>Not for the add-ons' own install folders (their program must run at Low) or the browser engine's profile (its
/// sandboxed helpers run at Low and read it).</para>
/// </summary>
public static class NoReadUp
{
    // ML = mandatory label; OICI = files and folders inside inherit it; NR NW NX = no read, write or execute up; ME = Medium.
    private const string Sddl = "S:(ML;OICI;NRNWNX;;;ME)";
    // ADR-126: the same label on one folder or file only (the cache root, whose add-on and browser folders stay readable).
    private const string RootOnlySddl = "S:(ML;;NRNWNX;;;ME)";
    private const string InheritedAce = "(ML;OICI;NRNWNX;;;ME)", RootOnlyAce = "(ML;;NRNWNX;;;ME)";

    /// <summary>Folders that couldn't be labelled this run and why (logged; shown under Security &amp; privacy).</summary>
    public static readonly ConcurrentDictionary<string, string> Failures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Self-test only: a Win32 error to report for a path instead of labelling it (as on FAT or a network drive).</summary>
    public static Func<string, int>? FailForTest { get; set; }
    // Labelled this run. A hit is re-checked against the folder's own label (one security read): a folder deleted and
    // made again in the same session is a new folder without it, and is labelled again (2026-11-28 review).
    private static readonly ConcurrentDictionary<string, bool> Done = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Labels <paramref name="dir"/> and (through inheritance) what it holds. Returns null, or why it couldn't
    /// (logged; a folder on a FAT or network drive has no labels).</summary>
    public static string? Apply(string dir) => Apply(dir, inherit: true);

    /// <summary>Labels <paramref name="path"/> (a folder or a file) itself, without passing the label on (ADR-126).</summary>
    public static string? ApplyRootOnly(string path) => Apply(path, inherit: false);

    private static string? Apply(string dir, bool inherit)
    {
        string full;
        try { full = Path.GetFullPath(dir).TrimEnd('\\'); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return ex.Message; }
        var key = (inherit ? "i:" : "r:") + full;
        if (!(Directory.Exists(full) || !inherit && File.Exists(full))) return null;
        var ace = inherit ? InheritedAce : RootOnlyAce;
        if (Done.ContainsKey(key) && HasLabel(full, ace)) return null;
        if (TestMode.Running && FailForTest?.Invoke(full) is { } simulated and not 0) return Fail(full, simulated);   // only in the self-test
        // Already labelled (its own label, not an inherited one): nothing to set, and no walk of the tree at every start.
        if (HasLabel(full, ace)) { Done[key] = true; Failures.TryRemove(full, out _); return null; }
        IntPtr sd = IntPtr.Zero;
        try
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(inherit ? Sddl : RootOnlySddl, 1, out sd, IntPtr.Zero)) return Fail(full, Marshal.GetLastWin32Error());
            if (!GetSecurityDescriptorSacl(sd, out _, out var sacl, out _)) return Fail(full, Marshal.GetLastWin32Error());
            // SetNamedSecurityInfo also gives the inheritable label to what is already in the folder.
            int rc = SetNamedSecurityInfoW(full, 1 /*SE_FILE_OBJECT*/, 0x10 /*LABEL_SECURITY_INFORMATION*/, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, sacl);
            if (rc != 0) return Fail(full, rc);
            Done[key] = true;
            Failures.TryRemove(full, out _);
            return null;
        }
        finally { if (sd != IntPtr.Zero) LocalFree(sd); }
    }

    private static string Fail(string dir, int code)
    {
        var why = $"Windows could not keep sandboxed add-ons out of {Path.GetFileName(dir)} (error {code})";
        Log.Write(why, new System.ComponentModel.Win32Exception(code));
        Failures[dir] = why;
        return why;
    }

    private static bool HasLabel(string path, string ace)
    {
        if (GetNamedSecurityInfoW(path, 1, 0x10, out _, out _, out _, out _, out var sd) != 0) return false;
        try
        {
            if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(sd, 1, 0x10, out var s, out _)) return false;
            try { return (Marshal.PtrToStringUni(s) ?? "").Contains(ace, StringComparison.OrdinalIgnoreCase); }
            finally { LocalFree(s); }
        }
        finally { LocalFree(sd); }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, int revision, out IntPtr sd, IntPtr size);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorSacl(IntPtr sd, out bool present, out IntPtr sacl, out bool defaulted);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetNamedSecurityInfoW(string name, int type, int info, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetNamedSecurityInfoW(string name, int type, int info, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr sd);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(IntPtr sd, int revision, int info, out IntPtr text, out int length);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);
}
