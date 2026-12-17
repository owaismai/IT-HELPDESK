// Command-line arguments the Mikroserv setup gives Windows programs (sc.exe, itcc-agent.exe): kept apart from SetupEngine so the agent
// tests (Linux) can check them (SetupServiceArgsTests).
namespace Itcc.Setup;

internal static class SetupArgs
{
    /// <summary>One argument in double quotes; a double quote inside becomes ' (names and notes typed in the setup).</summary>
    internal static string Quote(string s) => "\"" + s.Replace("\"", "'") + "\"";

    /// <summary>sc.exe's binPath for a program under "Program Files": the service's command line must keep the path in double
    /// quotes, so the argument is "\"C:\...\itcc-host.exe\"" (Windows' argument rules turn \" into a quote). 0.6.4 and 0.6.5 passed the
    /// quoted path through Quote, which turns inner quotes into ', so the service pointed at 'C:\...\itcc-host.exe' and StartService
    /// failed with 2 (file not found) on a fresh install (11 Dec 2026).</summary>
    internal static string ScBinPath(string exe) => "\"\\\"" + exe.Replace("\"", "") + "\\\"\"";
}
