// Small state files other processes read: state/last_ok_heartbeat holds the unix time of the last heartbeat the server
// accepted. ITCC Host watches its modification time to decide whether a newly installed agent version works.
// state/key_problem.txt says why the agent could not open the device key at its last start (`itcc-agent status` shows it).
using System.Globalization;
using Itcc.Shared;

namespace Itcc.Agent.Runtime;

public sealed class StateFiles(string lastOkHeartbeatFile)
{
    public string LastOkHeartbeatFile { get; } = lastOkHeartbeatFile;

    public void WriteLastOkHeartbeat(DateTimeOffset at) =>
        AtomicFile.WriteAllText(LastOkHeartbeatFile, at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

    /// <summary>Records why the device key cannot be opened, or (null) removes the record once it can.</summary>
    public static void WriteKeyProblem(string file, string? problem)
    {
        try
        {
            if (problem is null) { if (File.Exists(file)) File.Delete(file); }
            else AtomicFile.WriteAllText(file, $"{DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)} {problem}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // only a note for `status`; the log has it too
        }
    }

    public static string? ReadKeyProblem(string file)
    {
        try { return File.Exists(file) ? File.ReadAllText(file).Trim() : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The time written in the file, or null when there is none yet.</summary>
    public DateTimeOffset? ReadLastOkHeartbeat()
    {
        try
        {
            var text = File.ReadAllText(LastOkHeartbeatFile).Trim();
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix) ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or IOException)
        {
            return null;
        }
    }
}
