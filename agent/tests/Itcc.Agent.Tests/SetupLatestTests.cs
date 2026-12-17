// The Mikroserv setup's reading of /download/windows/latest.json (10 Dec 2026): the three programs with a sha256 and a size are
// required, anything else is refused before a byte is downloaded; versions compare as versions.
using Itcc.Setup;
using Xunit;

namespace Itcc.Agent.Tests;

public class SetupLatestTests
{
    private static string Json(string version = "0.6.0", string? drop = null, string sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef") =>
        "{\"version\":\"" + version + "\",\"released_at\":\"2026-12-10T20:00:00Z\",\"server\":null,\"setup\":null,\"files\":[" +
        string.Join(",", Latest.Programs.Where(n => n != drop).Select(n => "{\"name\":\"" + n + "\",\"sha256\":\"" + sha + "\",\"size\":1234}")) + "]}";

    [Fact]
    public void Reads_a_good_release()
    {
        var l = Latest.Parse(Json());
        Assert.Equal("0.6.0", l.Version);
        Assert.Equal(3, l.Files.Count);
        Assert.Equal(1234, l.Files[0].Size);
    }

    [Theory]
    [InlineData("1.0; rm", null, null)]
    [InlineData("0.6.0", "itcc-host.exe", null)]
    [InlineData("0.6.0", null, "ABC")]
    public void Refuses_a_bad_release(string version, string? drop, string? sha)
    {
        Assert.Throws<InvalidDataException>(() => Latest.Parse(sha is null ? Json(version, drop) : Json(version, drop, sha)));
    }

    [Fact]
    public void Versions_compare_as_versions()
    {
        Assert.True(Latest.Compare("0.10.0", "0.9.0") > 0);
        Assert.Equal(0, Latest.Compare("0.6.0", "0.6.0"));
        Assert.True(Latest.Compare("0.5.1", "0.6.0") < 0);
    }
}
