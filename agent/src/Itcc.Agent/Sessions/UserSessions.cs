// Who is signed in to this PC and how a helper is started in their session. IUserSessions has a Windows implementation
// (WindowsUserSessions: WTSEnumerateSessions, the SID from the session's own token, CreateProcessAsUser) and stand-ins:
// NoUserSessions on other systems (developer runs: nobody to ask) and a fake in the tests.
namespace Itcc.Agent.Sessions;

/// <summary>A Windows session with a user in it. Username = DOMAIN\user; Sid from the session's token when Windows gave it.</summary>
public sealed record UserSession(int SessionId, string State, string Username, string? Sid, bool IsConsole)
{
    public bool IsActive => State == "Active";
}

/// <summary>A started itcc-helper.exe process.</summary>
public interface IHelperProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
    void Kill();
}

public sealed class HelperLaunchException(string message, Exception? inner = null) : Exception(message, inner);

public interface IUserSessions
{
    /// <summary>Null when helpers can be started here; otherwise why not (then the agent asks nobody).</summary>
    string? Unavailable { get; }

    /// <summary>Every session with a signed-in user (session 0 never).</summary>
    IReadOnlyList<UserSession> List();

    /// <summary>Starts "<paramref name="helperExe"/>" run --session N --pipe NAME as the session's user, on its desktop. Throws HelperLaunchException.</summary>
    IHelperProcess StartHelper(UserSession session, string helperExe, string pipeName);
}

/// <summary>Not Windows: nobody is signed in as far as the agent is concerned, so user steps and consent answer no_user.</summary>
public sealed class NoUserSessions : IUserSessions
{
    public string? Unavailable => "user sessions and the ITCC helper exist only on Windows";
    public IReadOnlyList<UserSession> List() => [];
    public IHelperProcess StartHelper(UserSession session, string helperExe, string pipeName) => throw new HelperLaunchException(Unavailable!);
}

public static class UserSessionsFactory
{
    public static IUserSessions ForThisMachine() => OperatingSystem.IsWindows() ? new Windows.WindowsUserSessions() : new NoUserSessions();
}
