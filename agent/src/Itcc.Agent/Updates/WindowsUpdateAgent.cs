// The real Windows Update Agent, through its COM automation objects (late bound, IDispatch): Microsoft.Update.Session for
// searching, downloading and installing, Microsoft.Update.SystemInfo for the reboot flag, Microsoft.Update.AutoUpdate for the
// last search / install times. WUA allows download and install only on the PC itself (never from another computer), so this
// runs inside the agent, as SYSTEM. Every COM error is turned into a WuaException with its HRESULT. Windows only.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Itcc.Agent.Inventory.Windows;

namespace Itcc.Agent.Updates;

[SupportedOSPlatform("windows")]
public sealed class WindowsUpdateAgent : IUpdateAgent
{
    public const string VisibleCriteria = "IsInstalled=0 and IsHidden=0 and Type='Software'";
    public const string HiddenCriteria = "IsInstalled=0 and IsHidden=1 and Type='Software'";
    private const string ClientId = "GOLDNET ITCC Agent";

    public UpdateSearch Search(bool hidden) => Com(() =>
    {
        var criteria = hidden ? HiddenCriteria : VisibleCriteria;
        dynamic session = Create("Microsoft.Update.Session");
        session.ClientApplicationID = ClientId;
        dynamic searcher = session.CreateUpdateSearcher();
        searcher.Online = true;
        dynamic result = searcher.Search(criteria);
        int code = result.ResultCode;
        if (!WuaResultCodes.IsSuccess(code)) throw new WuaException(unchecked((int)0x80240022), $"the search ended {WuaResultCodes.Name(code)}");
        dynamic updates = result.Updates;
        int count = updates.Count;
        var list = new List<UpdateInfo>(count);
        var native = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < count; i++)
        {
            dynamic u = Item((object)updates, i);
            string id = u.Identity.UpdateID;
            native[id] = u;
            list.Add(Read((object)u, id));
        }
        return new UpdateSearch(list, criteria, DateTimeOffset.UtcNow, new NativeSearch(session, native));
    });

    public bool RebootRequired() => Com(() =>
    {
        dynamic info = Create("Microsoft.Update.SystemInfo");
        return (bool)info.RebootRequired;
    });

    public (DateTimeOffset? LastSearch, DateTimeOffset? LastInstall) LastResults() => Com(() =>
    {
        dynamic au = Create("Microsoft.Update.AutoUpdate");
        dynamic results = au.Results;
        return (Utc((object?)results.LastSearchSuccessDate), Utc((object?)results.LastInstallationSuccessDate));
    });

    public (bool Pending, IReadOnlyList<string> Reasons) PendingRebootKeys()
    {
        var (pending, reasons) = WindowsRegistry.PendingReboot();
        return (pending, reasons);
    }

    public InstallerState Installer() => Com(() =>
    {
        dynamic session = Create("Microsoft.Update.Session");
        session.ClientApplicationID = ClientId;
        dynamic installer = session.CreateUpdateInstaller();
        return new InstallerState((bool)installer.IsBusy, (bool)installer.RebootRequiredBeforeInstallation);
    });

    public UpdateItemOutcome Download(UpdateSearch search, string updateId) => Com(() =>
    {
        var (session, update) = Find(search, updateId);
        dynamic one = Create("Microsoft.Update.UpdateColl");
        one.Add(update);
        dynamic downloader = session.CreateUpdateDownloader();
        downloader.ClientApplicationID = ClientId;
        downloader.Updates = one;
        dynamic result = downloader.Download();
        dynamic item = result.GetUpdateResult(0);
        int code = item.ResultCode;
        int hresult = item.HResult;
        if (hresult == 0) hresult = (int)result.HResult;
        return new UpdateItemOutcome(code, hresult);
    });

    public UpdateItemOutcome Install(UpdateSearch search, string updateId) => Com(() =>
    {
        var (session, update) = Find(search, updateId);
        if (!(bool)update.EulaAccepted) update.AcceptEula();      // as Windows Update itself does for an approved update
        dynamic one = Create("Microsoft.Update.UpdateColl");
        one.Add(update);
        dynamic installer = session.CreateUpdateInstaller();
        installer.ClientApplicationID = ClientId;
        installer.AllowSourcePrompts = false;
        installer.ForceQuiet = true;
        installer.Updates = one;
        dynamic result = installer.Install();
        dynamic item = result.GetUpdateResult(0);
        int code = item.ResultCode;
        int hresult = item.HResult;
        if (hresult == 0) hresult = (int)result.HResult;
        return new UpdateItemOutcome(code, hresult, (bool)item.RebootRequired || (bool)result.RebootRequired);
    });

    public void SetHidden(UpdateSearch search, string updateId, bool hidden) => Com(() =>
    {
        var (_, update) = Find(search, updateId);
        update.IsHidden = hidden;
        return true;
    });

    // ---- COM plumbing ----------------------------------------------------------------------------------------------------

    private sealed record NativeSearch(object Session, Dictionary<string, object> Updates);

    private static (dynamic Session, dynamic Update) Find(UpdateSearch search, string updateId)
    {
        if (search.Native is not NativeSearch native || !native.Updates.TryGetValue(updateId, out var update))
            throw new WuaException(unchecked((int)0x80240024), $"update {updateId} is not in this search");
        return (native.Session, update);
    }

    private static dynamic Create(string progId)
    {
        var type = Type.GetTypeFromProgID(progId, throwOnError: false)
            ?? throw new WuaException(unchecked((int)0x80040154), $"{progId} is not registered on this PC (Windows Update Agent missing)");
        return Activator.CreateInstance(type) ?? throw new WuaException(unchecked((int)0x80004005), $"{progId} could not be created");
    }

    /// <summary>Runs a WUA call; COM errors (and access denied, which .NET maps to UnauthorizedAccessException) become WuaException.</summary>
    private static T Com<T>(Func<T> call)
    {
        try
        {
            return call();
        }
        catch (WuaException)
        {
            throw;
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or InvalidCastException or ArgumentException
                                       or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidComObjectException
                                       or System.Reflection.TargetInvocationException or MissingMemberException)
        {
            if (e is System.Reflection.TargetInvocationException { InnerException: { } inner }) e = inner;
            var code = e is UnauthorizedAccessException ? unchecked((int)0x80070005) : e.HResult;
            throw new WuaException(code, e.Message.Trim());
        }
    }

    /// <summary>
    /// Element i of a WUA collection: its Item property read through IDispatch (DISPATCH_PROPERTYGET), as PowerShell's
    /// .Item(i) does; a late-bound C# method call would ask for DISPATCH_METHOD, which a property does not have to accept.
    /// </summary>
    private static object Item(object collection, int index) =>
        collection.GetType().InvokeMember("Item", System.Reflection.BindingFlags.GetProperty, null, collection, [index], CultureInfo.InvariantCulture)
        ?? throw new WuaException(unchecked((int)0x80004003), $"item {index} of a Windows Update collection is empty");

    private static UpdateInfo Read(object update, string id)
    {
        dynamic u = update;
        var kbs = new List<string>();
        dynamic kbIds = u.KBArticleIDs;
        int kbCount = kbIds.Count;
        for (var i = 0; i < kbCount; i++)
        {
            string raw = (string)Item((object)kbIds, i);
            if (WindowsUpdateTools.NormaliseKb(raw) is { } kb) kbs.Add(kb);
        }
        var categories = new List<string>();
        dynamic cats = u.Categories;
        int catCount = cats.Count;
        for (var i = 0; i < catCount && i < 10; i++)
        {
            dynamic category = Item((object)cats, i);
            string name = category.Name;
            categories.Add(name);
        }
        dynamic behaviour = u.InstallationBehavior;
        int reboot = behaviour.RebootBehavior;
        bool userInput = behaviour.CanRequestUserInput;
        string? severity = u.MsrcSeverity;
        return new UpdateInfo(id, (string)u.Title, kbs, string.IsNullOrWhiteSpace(severity) ? null : severity, Bytes((object?)u.MaxDownloadSize), Bytes((object?)u.MinDownloadSize),
            (bool)u.IsDownloaded, (bool)u.IsHidden, (bool)u.IsMandatory,
            reboot switch { 0 => "never_reboots", 1 => "always_requires_reboot", 2 => "can_request_reboot", _ => null },
            categories, userInput, Utc((object?)u.LastDeploymentChangeTime));
    }

    private static long? Bytes(object? value) => value switch
    {
        null => null,
        decimal d when d >= 0 => (long)d,
        IConvertible c => Convert.ToInt64(c, CultureInfo.InvariantCulture),
        _ => null,
    };

    /// <summary>WUA dates are UTC VARIANT dates; never = null (or DBNull, or the year 1899 zero date).</summary>
    private static DateTimeOffset? Utc(object? value) =>
        value is DateTime t && t.Year > 1900 ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)) : null;
}
