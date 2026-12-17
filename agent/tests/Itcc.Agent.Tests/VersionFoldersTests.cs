// Old agent version folders are pruned (10 Dec 2026): only once the host kept the current version and no update is pending, and
// never the current, previous or running version.
using Itcc.Agent.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Itcc.Agent.Tests;

public class VersionFoldersTests
{
    private static readonly string[] Folders = ["0.4.9", "0.5.0", "0.5.1", "0.5.2", ".staging-0.5.2-abc", "modules", "notes"];

    [Fact]
    public void Keeps_current_previous_and_running()
    {
        Assert.Equal([".staging-0.5.2-abc", "0.4.9"], VersionFolders.ToDelete(Folders, "0.5.2", "0.5.1", trial: false, pending: false, running: "0.5.0"));
        Assert.Equal([".staging-0.5.2-abc", "0.4.9", "0.5.0"], VersionFolders.ToDelete(Folders, "0.5.2", "0.5.1", false, false, "0.5.2"));
    }

    [Fact]
    public void Nothing_while_trying_a_version_or_pending_or_unknown()
    {
        Assert.Empty(VersionFolders.ToDelete(Folders, "0.5.2", "0.5.1", trial: true, pending: false, running: "0.5.2"));
        Assert.Empty(VersionFolders.ToDelete(Folders, "0.5.2", "0.5.1", trial: false, pending: true, running: "0.5.2"));
        Assert.Empty(VersionFolders.ToDelete(Folders, null, null, false, false, "0.5.2"));
    }

    [Fact]
    public void Prune_reads_current_json_and_deletes()
    {
        var v = Path.Combine(Path.GetTempPath(), "itcc-vf-" + Guid.NewGuid().ToString("N"));
        foreach (var f in Folders) Directory.CreateDirectory(Path.Combine(v, f));
        File.WriteAllText(Path.Combine(v, "0.4.9", "itcc-agent.exe"), "x");
        File.WriteAllText(Path.Combine(v, "current.json"), """{"version": "0.5.2", "previous": "0.5.1", "switched_at": 1, "trial": false}""");
        Assert.Equal([".staging-0.5.2-abc", "0.4.9", "0.5.0"], VersionFolders.Prune(v, "0.5.2", NullLogger.Instance));
        Assert.Equal(["0.5.1", "0.5.2", "modules", "notes"], Directory.GetDirectories(v).Select(d => Path.GetFileName(d)!).Order(StringComparer.Ordinal).ToArray());

        File.WriteAllText(Path.Combine(v, "current.json"), """{"version": "0.5.2", "previous": "0.5.1", "trial": true}""");
        Directory.CreateDirectory(Path.Combine(v, "0.4.0"));
        Assert.Empty(VersionFolders.Prune(v, "0.5.2", NullLogger.Instance));
    }
}
