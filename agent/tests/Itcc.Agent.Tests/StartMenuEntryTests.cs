// The ITCC Support Start menu entry (10 Dec 2026): when the agent keeps it (installed layout only) and when it refreshes the stable
// copy of the helper (missing or older only: an MSI's newer copy is never downgraded). Writing the .lnk itself needs Windows.
using Itcc.Agent.Runtime;
using Itcc.Shared.Config;
using Itcc.Shared.Helper;
using Xunit;

namespace Itcc.Agent.Tests;

public class StartMenuEntryTests
{
    [Fact]
    public void Installed_layout_is_versions_folder_under_the_program_dir()
    {
        var root = Path.Combine(Path.GetTempPath(), "itcc-sm", "ITCC");
        var paths = new AgentPaths(Path.Combine(root, "data"), root);
        Assert.True(StartMenuEntry.IsInstalledLayout(paths, Path.Combine(root, "versions", "0.5.1") + Path.DirectorySeparatorChar));
        Assert.True(StartMenuEntry.IsInstalledLayout(paths, Path.Combine(root, "versions", "0.5.1")));
        Assert.False(StartMenuEntry.IsInstalledLayout(paths, root));
        Assert.False(StartMenuEntry.IsInstalledLayout(paths, Path.Combine(Path.GetTempPath(), "build", "bin")));
        Assert.Equal(Path.Combine(root, "ITCC Support.exe"), StartMenuEntry.SupportExe(paths));
    }

    [Theory]
    [InlineData(null, "0.5.1.0", true)]       // no copy yet (a self-updated PC)
    [InlineData("0.5.0.0", "0.5.1.0", true)]  // older copy
    [InlineData("0.5.1.0", "0.5.1.0", false)] // up to date
    [InlineData("0.6.0.0", "0.5.1.0", false)] // an MSI's newer copy wins
    [InlineData(null, null, false)]           // the running helper's version unknown: leave it
    public void Copies_only_when_missing_or_older(string? have, string? running, bool copy) =>
        Assert.Equal(copy, StartMenuEntry.NeedsCopy(have is null ? null : Version.Parse(have), running is null ? null : Version.Parse(running)));

    [Fact]
    public void Ensure_does_nothing_outside_an_installed_windows_pc()
    {
        var dir = Path.Combine(Path.GetTempPath(), "itcc-sm-" + Guid.NewGuid().ToString("N"));
        var paths = new AgentPaths(Path.Combine(dir, "data"), dir);
        StartMenuEntry.Ensure(paths, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        Assert.False(File.Exists(StartMenuEntry.SupportExe(paths)));
        Assert.Equal("GOLDNET.ITCC.Support", HelperAppId.Value);
    }

    [Fact]
    public void No_shipped_code_uses_the_trimmed_framework_COM_interfaces()
    {
        // 11 Dec 2026: the builds trim System.Private.CoreLib, so its ComTypes interfaces lose the methods nothing calls and their
        // vtable slots shift (agent 0.6.0 stopped at every start). COM interfaces are declared in our own, untrimmed assemblies.
        var src = Path.Combine(RepoTools.Root(), "agent", "src");
        var bad = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "Itcc.Setup" + Path.DirectorySeparatorChar))   // net48, not trimmed
            .Where(f => File.ReadAllText(f).Contains("InteropServices.ComTypes"))
            .Select(Path.GetFileName).ToList();
        Assert.Empty(bad);
    }
}
