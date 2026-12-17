// The Windows Update Agent as the ITCC agent uses it. IUpdateProbe is the read-only part (the inventory's "updates"
// section); IUpdateAgent adds the actions behind the wu.* native tools. Every call is synchronous and may block for minutes
// (WUA has no cheap way to stop a search or an install part way): callers run them on their own thread with a time cap
// (Updates/WindowsUpdateTools.cs, UpdateSearchCache.cs). Errors are thrown as WuaException with WUA's HRESULT.
namespace Itcc.Agent.Updates;

public interface IUpdateProbe
{
    /// <summary>
    /// A fresh (online) search for software updates that are not installed: <paramref name="hidden"/> false =
    /// "IsInstalled=0 and IsHidden=0 and Type='Software'", true = the hidden ones ("IsHidden=1").
    /// </summary>
    UpdateSearch Search(bool hidden);

    /// <summary>WUA's own view (Microsoft.Update.SystemInfo.RebootRequired).</summary>
    bool RebootRequired();

    /// <summary>Microsoft.Update.AutoUpdate.Results: the last successful search and install (UTC), null when never.</summary>
    (DateTimeOffset? LastSearch, DateTimeOffset? LastInstall) LastResults();

    /// <summary>The pending-reboot registry keys (Component Based Servicing, WindowsUpdate\Auto Update, PendingFileRenameOperations).</summary>
    (bool Pending, IReadOnlyList<string> Reasons) PendingRebootKeys();
}

public interface IUpdateAgent : IUpdateProbe
{
    InstallerState Installer();

    /// <summary>Downloads one update of <paramref name="search"/> (by its UpdateId).</summary>
    UpdateItemOutcome Download(UpdateSearch search, string updateId);

    /// <summary>Installs one update of <paramref name="search"/> (accepting its EULA). Never restarts the PC.</summary>
    UpdateItemOutcome Install(UpdateSearch search, string updateId);

    /// <summary>Marks one update of <paramref name="search"/> hidden or not.</summary>
    void SetHidden(UpdateSearch search, string updateId, bool hidden);
}

public static class UpdateAgents
{
    /// <summary>The real Windows Update Agent on Windows; null elsewhere (the updates section then says "not measured").</summary>
    public static IUpdateAgent? ForThisMachine() => OperatingSystem.IsWindows() ? new WindowsUpdateAgent() : null;
}
