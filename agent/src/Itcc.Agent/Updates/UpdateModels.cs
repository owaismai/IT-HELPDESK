// What the Windows Update Agent (WUA) reports, in plain types the rest of the agent and the tests use: one pending update,
// a search, the outcome of downloading / installing one update, and WUA's error codes (HRESULTs) with readable text for the
// common ones. The COM side is Updates/WindowsUpdateAgent.cs (Windows only); FakeUpdateAgent stands in for it in tests.
using System.Globalization;

namespace Itcc.Agent.Updates;

/// <summary>
/// One update the search found (not installed). Sizes are bytes; KB ids carry the "KB" prefix; LastDeploymentChangeTime is
/// Microsoft's date for the update (IUpdate.LastDeploymentChangeTime, UTC), null when WUA gives none.
/// </summary>
public sealed record UpdateInfo(
    string UpdateId,
    string Title,
    IReadOnlyList<string> KbIds,
    string? Severity,
    long? MaxDownloadBytes,
    long? MinDownloadBytes,
    bool IsDownloaded,
    bool IsHidden,
    bool IsMandatory,
    string? RebootBehavior,
    IReadOnlyList<string> Categories,
    bool NeedsUserInput,
    DateTimeOffset? LastDeploymentChangeTime = null);

/// <summary>
/// The result of one WUA search. <see cref="Native"/> is the COM search result the Windows agent acts on later (download,
/// install, hide); it never leaves the agent.
/// </summary>
public sealed record UpdateSearch(IReadOnlyList<UpdateInfo> Updates, string Criteria, DateTimeOffset SearchedAt, object? Native = null);

/// <summary>How downloading or installing one update ended: WUA's OperationResultCode, the HRESULT and the reboot flag.</summary>
public sealed record UpdateItemOutcome(int ResultCode, int HResult, bool RebootRequired = false);

/// <summary>The installer's state before an install: busy with another install, or a reboot needed before anything installs.</summary>
public sealed record InstallerState(bool IsBusy, bool RebootRequiredBeforeInstallation);

/// <summary>A WUA call that failed with an HRESULT (COM error, access denied, ...).</summary>
public sealed class WuaException(int hresult, string message) : Exception(message)
{
    public int Code { get; } = hresult;
    public string Describe() => WuaErrors.Describe(Code, Message);
}

public static class WuaResultCodes
{
    // OperationResultCode (wuapi.h): orcNotStarted 0, orcInProgress 1, orcSucceeded 2, orcSucceededWithErrors 3, orcFailed 4, orcAborted 5.
    public const int NotStarted = 0, InProgress = 1, Succeeded = 2, SucceededWithErrors = 3, Failed = 4, Aborted = 5;

    public static string Name(int code) => code switch
    {
        NotStarted => "not_started",
        InProgress => "in_progress",
        Succeeded => "succeeded",
        SucceededWithErrors => "succeeded_with_errors",
        Failed => "failed",
        Aborted => "aborted",
        _ => $"code_{code}",
    };

    public static bool IsSuccess(int code) => code is Succeeded or SucceededWithErrors;
}

/// <summary>WUA / Windows HRESULTs as "0x80240022" plus the symbolic name and a sentence a technician can act on.</summary>
public static class WuaErrors
{
    private static readonly Dictionary<uint, (string Name, string Text)> Known = new()
    {
        [0x80240022] = ("WU_E_ALL_UPDATES_FAILED", "the operation failed for every update"),
        [0x8024402C] = ("WU_E_PT_WINHTTP_NAME_NOT_RESOLVED", "the update server's or proxy's name could not be resolved (DNS or proxy settings)"),
        [0x80070005] = ("E_ACCESSDENIED", "access denied: Windows Update needs the agent to run as SYSTEM (or elevated)"),
        [0x80240016] = ("WU_E_INSTALL_NOT_ALLOWED", "another installation is running or the PC must restart first"),
        [0x8024001E] = ("WU_E_SERVICE_STOP", "the Windows Update service or Windows was shutting down"),
        [0x80240020] = ("WU_E_NO_INTERACTIVE_USER", "the update needs a signed-in user"),
        [0x80240024] = ("WU_E_NO_UPDATE", "there are no updates"),
        [0x8024000B] = ("WU_E_CALL_CANCELLED", "the operation was cancelled"),
        [0x8024002E] = ("WU_E_WU_DISABLED", "access to Windows Update is turned off by policy"),
        [0x80240438] = ("WU_E_PT_ENDPOINT_UNREACHABLE", "no route or network connection to the update server"),
        [0x80244022] = ("WU_E_PT_HTTP_STATUS_SERVICE_UNAVAIL", "the update server answered 503 (service unavailable)"),
        [0x80246007] = ("WU_E_DM_NOTDOWNLOADED", "the update has not been downloaded"),
        [0x80070422] = ("ERROR_SERVICE_DISABLED", "the Windows Update service (wuauserv) is disabled"),
        [0x80072EE2] = ("ERROR_INTERNET_TIMEOUT", "the connection to the update server timed out"),
        [0x80072EFD] = ("ERROR_INTERNET_CANNOT_CONNECT", "the update server could not be reached"),
    };

    /// <summary>"0x80240022" for any HRESULT.</summary>
    public static string Hex(int hresult) => "0x" + ((uint)hresult).ToString("X8", CultureInfo.InvariantCulture);

    /// <summary>"0x8024402C WU_E_PT_WINHTTP_NAME_NOT_RESOLVED: the update server's ... "; unknown codes keep Windows' own message.</summary>
    public static string Describe(int hresult, string? fallback = null)
    {
        if (Known.TryGetValue((uint)hresult, out var k)) return $"{Hex(hresult)} {k.Name}: {k.Text}";
        var text = string.IsNullOrWhiteSpace(fallback) ? "Windows Update error" : fallback.Trim();
        return $"{Hex(hresult)}: {text}";
    }

    public static string? NameOf(int hresult) => Known.TryGetValue((uint)hresult, out var k) ? k.Name : null;
}
