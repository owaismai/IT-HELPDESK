// Where the agent keeps its files. Windows: program files in C:\Program Files\ITCC, data in C:\ProgramData\ITCC with
// keys\, state\, journal\, tools\, packages\, backups\, logs\, tmp\ (planning/06_AGENT.md 9.1; tmp\ = TEMP of the tools). Other systems (developer runs):
// $ITCC_DATA_DIR, or ~/.local/share/itcc.
namespace Itcc.Shared.Config;

public sealed record AgentPaths(string DataDir, string ProgramDir)
{
    public string Keys => Path.Combine(DataDir, "keys");
    public string State => Path.Combine(DataDir, "state");
    public string Journal => Path.Combine(DataDir, "journal");
    public string Tools => Path.Combine(DataDir, "tools");
    public string Packages => Path.Combine(DataDir, "packages");
    public string Backups => Path.Combine(DataDir, "backups");
    public string Logs => Path.Combine(DataDir, "logs");
    /// <summary>TEMP / TMP of every tool the agent runs, and each run's params file (planning/06 9.2).</summary>
    public string Tmp => Path.Combine(DataDir, "tmp");
    public string SettingsFile => Path.Combine(State, "agent.json");
    public string LastOkHeartbeatFile => Path.Combine(State, "last_ok_heartbeat");
    /// <summary>Why the agent could not open the device key at its last start (absent = it could).</summary>
    public string KeyStatusFile => Path.Combine(State, "key_problem.txt");
    public string ManifestFile => Path.Combine(State, "manifest.json");
    public string Versions => Path.Combine(ProgramDir, "versions");

    public void EnsureDataFolders()
    {
        foreach (var dir in new[] { DataDir, Keys, State, Journal, Tools, Packages, Backups, Logs, Tmp }) Directory.CreateDirectory(dir);
    }

    public static string DefaultDataDir()
    {
        var fromEnv = Environment.GetEnvironmentVariable("ITCC_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(fromEnv)) return Path.GetFullPath(fromEnv);
        if (OperatingSystem.IsWindows()) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ITCC");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "itcc");
    }

    /// <summary>
    /// The install folder: on Windows C:\Program Files\ITCC (the agent itself runs from versions\&lt;v&gt;\ below it);
    /// elsewhere the folder the agent runs from.
    /// </summary>
    public static string DefaultProgramDir()
    {
        var fromEnv = Environment.GetEnvironmentVariable("ITCC_PROGRAM_DIR");
        if (!string.IsNullOrWhiteSpace(fromEnv)) return Path.GetFullPath(fromEnv);
        if (OperatingSystem.IsWindows()) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ITCC");
        return AppContext.BaseDirectory;
    }

    public static AgentPaths Default(string? dataDir = null, string? programDir = null) =>
        new(dataDir is null ? DefaultDataDir() : Path.GetFullPath(dataDir), programDir is null ? DefaultProgramDir() : Path.GetFullPath(programDir));
}
