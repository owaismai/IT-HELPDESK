// A Windows Update Agent for tests and developer runs on Linux: a list of pending updates, scripted outcomes per update
// (result code, HRESULT, reboot), errors to throw on search / download / install, and a record of every call, so the wu.*
// tools and the updates section are tested without Windows.
namespace Itcc.Agent.Updates;

public sealed class FakeUpdateAgent : IUpdateAgent
{
    public List<UpdateInfo> Pending { get; } = [];
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    /// <summary>Thrown by Search (e.g. new WuaException(unchecked((int)0x8024402C), "...")).</summary>
    public Exception? SearchError { get; set; }
    /// <summary>Called inside Search (tests block here to test the time cap).</summary>
    public Action? OnSearch { get; set; }
    public Dictionary<string, UpdateItemOutcome> DownloadOutcomes { get; } = [];
    public Dictionary<string, UpdateItemOutcome> InstallOutcomes { get; } = [];
    public Dictionary<string, Exception> InstallErrors { get; } = [];
    public InstallerState InstallerNow { get; set; } = new(false, false);
    public bool WuaRebootRequired { get; set; }
    public DateTimeOffset? LastSearch { get; set; }
    public DateTimeOffset? LastInstall { get; set; }
    public (bool, IReadOnlyList<string>) RegistryReboot { get; set; } = (false, []);
    public List<string> Calls { get; } = [];
    public int Searches;

    public UpdateSearch Search(bool hidden)
    {
        Interlocked.Increment(ref Searches);
        lock (Calls) Calls.Add(hidden ? "search hidden" : "search");
        OnSearch?.Invoke();
        if (SearchError is not null) throw SearchError;
        List<UpdateInfo> found;
        lock (Pending) found = Pending.Where(u => u.IsHidden == hidden).ToList();
        return new UpdateSearch(found, hidden ? "IsInstalled=0 and IsHidden=1 and Type='Software'" : "IsInstalled=0 and IsHidden=0 and Type='Software'", Now(), "fake");
    }

    public bool RebootRequired() => WuaRebootRequired;

    public (DateTimeOffset? LastSearch, DateTimeOffset? LastInstall) LastResults() => (LastSearch, LastInstall);

    public (bool Pending, IReadOnlyList<string> Reasons) PendingRebootKeys() => RegistryReboot;

    public InstallerState Installer() => InstallerNow;

    public UpdateItemOutcome Download(UpdateSearch search, string updateId)
    {
        lock (Calls) Calls.Add($"download {updateId}");
        var outcome = DownloadOutcomes.GetValueOrDefault(updateId, new UpdateItemOutcome(WuaResultCodes.Succeeded, 0));
        if (WuaResultCodes.IsSuccess(outcome.ResultCode)) Replace(updateId, u => u with { IsDownloaded = true });
        return outcome;
    }

    public UpdateItemOutcome Install(UpdateSearch search, string updateId)
    {
        lock (Calls) Calls.Add($"install {updateId}");
        if (InstallErrors.TryGetValue(updateId, out var error)) throw error;
        var outcome = InstallOutcomes.GetValueOrDefault(updateId, new UpdateItemOutcome(WuaResultCodes.Succeeded, 0));
        if (WuaResultCodes.IsSuccess(outcome.ResultCode))
        {
            lock (Pending) Pending.RemoveAll(u => u.UpdateId == updateId);
            if (outcome.RebootRequired) WuaRebootRequired = true;
        }
        return outcome;
    }

    public void SetHidden(UpdateSearch search, string updateId, bool hidden)
    {
        lock (Calls) Calls.Add($"{(hidden ? "hide" : "unhide")} {updateId}");
        Replace(updateId, u => u.IsMandatory && hidden
            ? throw new WuaException(unchecked((int)0x80070057), "a mandatory update cannot be hidden")
            : u with { IsHidden = hidden });
    }

    private void Replace(string updateId, Func<UpdateInfo, UpdateInfo> change)
    {
        lock (Pending)
        {
            var i = Pending.FindIndex(u => u.UpdateId == updateId);
            if (i >= 0) Pending[i] = change(Pending[i]);
        }
    }

    /// <summary>A pending update for tests.</summary>
    public static UpdateInfo Update(string kb, string title, string? severity = "Important", long size = 50_000_000, bool downloaded = false,
        bool hidden = false, bool mandatory = false, bool needsUserInput = false, string reboot = "can_request_reboot", DateTimeOffset? published = null) =>
        new($"id-{kb}", title, [kb], severity, size, size / 2, downloaded, hidden, mandatory, reboot, ["Security Updates"], needsUserInput, published);
}
