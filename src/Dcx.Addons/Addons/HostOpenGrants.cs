using DcxManager.Services;

namespace DcxManager.Addons;

/// <summary>
/// ADR-127 (2026-11 review, gap 2): the remembered answers to an add-on's ui.openHost, one per add-on and host. They live
/// with the add-on in the encrypted settings (never in the add-on's folder) and go when the add-on is removed or changes
/// publisher or signer, and when the host is deleted. Settings > Add-ons lists them and revokes each one.
/// </summary>
public static class HostOpenGrants
{
    public static bool? Answer(InstalledAddon a, string hostId)
    {
        lock (a.HostOpenGrants) return a.HostOpenGrants.TryGetValue(hostId, out var v) ? v : null;
    }

    public static void Set(InstalledAddon a, string hostId, bool allowed)
    {
        lock (a.HostOpenGrants) a.HostOpenGrants[hostId] = allowed;
        AppSettings.Save();
    }

    /// <summary>The add-on's answers for hosts that still exist (host id, host name, allowed), by name; answers for hosts
    /// that no longer exist are dropped.</summary>
    public static List<(string HostId, string Host, bool Allowed)> Answers(InstalledAddon a)
    {
        var list = new List<(string HostId, string Host, bool Allowed)>();
        bool dropped = false;
        lock (a.HostOpenGrants)
            foreach (var (id, allowed) in a.HostOpenGrants.ToList())
                if (AppData.Current.FindHost(id) is { } h) list.Add((id, h.Display, allowed));
                else { a.HostOpenGrants.Remove(id); dropped = true; }
        if (dropped) AppSettings.Save();
        return list.OrderBy(x => x.Host, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Forgets one answer: the next ui.openHost for that host asks again.</summary>
    public static bool Revoke(InstalledAddon a, string hostId)
    {
        bool removed;
        lock (a.HostOpenGrants) removed = a.HostOpenGrants.Remove(hostId);
        if (!removed) return false;
        AppSettings.Save();
        AuditLog.Write("you", "addons", "add-on host answer revoked", a.Id + ": " + (AppData.Current.FindHost(hostId)?.Display ?? hostId));
        return true;
    }

    /// <summary>A deleted host: every add-on's answer for it goes.</summary>
    public static void ForgetHost(string hostId)
    {
        bool any = false;
        foreach (var a in AppSettings.Current.Addons)
            lock (a.HostOpenGrants) any |= a.HostOpenGrants.Remove(hostId);
        if (any) AppSettings.Save();
    }
}
