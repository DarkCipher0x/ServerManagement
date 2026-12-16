using System.Diagnostics;
using System.IO;
using DcxManager.Services;

namespace DcxManager.Ssh;

/// <summary>
/// Opens the host in Windows Terminal (or a console) with Windows' OpenSSH client — useful for ssh-agent, FIDO keys,
/// X11/agent forwarding or anything the built-in terminal doesn't do. A vault key is written to a private temp file
/// (current user only) that is deleted again a few seconds after ssh has read it.
/// </summary>
public static class ExternalSsh
{
    public static void Launch(HostEntry host)
    {
        // Offline mode (ADR-016): the first hop (the jump host, if any) is checked fully, the target without DNS.
        if (Offline.On)
        {
            var jump = AppData.Current.FindHost(host.JumpHostId);
            try { if (jump != null) Offline.EnforceStatic(host.Address, "external SSH terminal (through a jump host)"); }
            catch (OfflineBlockedException ex) { Offline.Tell(ex); return; }
            Offline.Run(jump?.Address ?? host.Address, "external SSH terminal", () => LaunchNow(host));
            return;
        }
        LaunchNow(host);
    }

    /// <summary>Why a host can't go on an OpenSSH command line, or null. A user name or address starting with '-' would be
    /// read by ssh as an option (-oProxyCommand=… runs a program), and host data can come from a shared library, an
    /// import or an add-on.</summary>
    public static string? Problem(HostEntry h)
    {
        static bool Bad(string v) => v.StartsWith('-') || v.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\'' or '`' or ';' or '&' or '|' or '<' or '>');
        // 2026-11-28 review: ',' separates jump hosts in ssh -J, and '@' splits user from host, so neither belongs in an address;
        // a user name may hold '@' (user@domain: ssh splits at the last one) but not ','.
        if (h.Address.Length == 0 || Bad(h.Address) || h.Address.IndexOfAny(new[] { ',', '@' }) >= 0) return $"the address of “{h.Display}” can't go on an ssh command line";
        if (Bad(h.Username) || h.Username.Contains(',')) return $"the user name of “{h.Display}” can't go on an ssh command line";
        return null;
    }

    /// <summary>ssh -J's [user@]host[:port]: no "@" without a user name, an IPv6 address in brackets (2026-11-28 review).</summary>
    public static string JumpSpec(HostEntry jump) =>
        (jump.Username.Length > 0 ? jump.Username + "@" : "") + (jump.Address.Contains(':') ? $"[{jump.Address}]" : jump.Address) + ":" + jump.Port;

    private static void LaunchNow(HostEntry host)
    {
        var jumpHost = AppData.Current.FindHost(host.JumpHostId);
        if ((Problem(host) ?? (jumpHost != null ? Problem(jumpHost) : null)) is { } why)
        {
            Ui.Dialogs.Info("External terminal", char.ToUpper(why[0]) + why[1..] + ". Fix it in the host's settings, or use the built-in terminal.");
            AuditLog.Write("you", host.Display, "external OpenSSH terminal refused", why);
            return;
        }
        var ssh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe");
        if (!File.Exists(ssh)) ssh = "ssh.exe";
        var args = new List<string> { "-p", host.Port.ToString() };
        string? tempKey = null;

        if (SshConnector.CredentialFor(host) is { Kind: CredentialKind.PrivateKey } key)
        {
            if (!string.IsNullOrEmpty(key.Passphrase) || key.Secret.Contains("PuTTY-User-Key-File"))
            {
                Ui.Dialogs.Info("External terminal", "This key has a passphrase or is a PuTTY .ppk; OpenSSH will prompt for it or can't read it. Load it into ssh-agent instead, or use the built-in terminal.");
            }
            var dir = PrivateFolders.Ensure(Path.Combine(AppInfo.CacheDir, "tmp"));   // 0.6.33: the key file is encrypted by Windows too
            tempKey = Path.Combine(dir, "k" + Guid.NewGuid().ToString("N"));
            KeyTools.ExportPrivateKey(key, tempKey);
            args.AddRange(new[] { "-i", tempKey, "-o", "IdentitiesOnly=yes" });
        }
        if (jumpHost is { } jump)
            args.AddRange(new[] { "-J", JumpSpec(jump) });
        args.Add("--");   // the destination is never an option
        args.Add(host.Username.Length > 0 ? $"{host.Username}@{host.Address}" : host.Address);

        var wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
        ProcessStartInfo psi;
        if (File.Exists(wt))
        {
            psi = new ProcessStartInfo(wt) { UseShellExecute = false };
            // wt splits its own command line at every ';' (even inside quotes): "\;" keeps one in the title.
            foreach (var a in new[] { "new-tab", "--title", host.Display.Replace(";", "\\;"), ssh }.Concat(args)) psi.ArgumentList.Add(a);
        }
        else
        {
            psi = new ProcessStartInfo(ssh) { UseShellExecute = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
        }
        Process.Start(psi);
        AuditLog.Write("you", host.Display, "opened external OpenSSH terminal");

        if (tempKey != null)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(20));
                try { File.Delete(tempKey); } catch { }
            });
        }
    }

    /// <summary>Removes any key files left behind by a crash.</summary>
    public static void CleanUp()
    {
        try { var dir = Path.Combine(AppInfo.CacheDir, "tmp"); if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
