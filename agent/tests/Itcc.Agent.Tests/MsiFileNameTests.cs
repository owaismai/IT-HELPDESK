// The server and enrolment code read from the installer's file name (ITCC's Add PC download link), and the names that carry none.
using Itcc.Agent.Runtime;

namespace Itcc.Agent.Tests;

public class MsiFileNameTests
{
    [Theory]
    [InlineData(@"C:\Users\anna\Downloads\ITCC-Setup-0.4.0_itcc.vcom.co.za_ABCD-EFGH.msi", "https://itcc.vcom.co.za", "ABCD-EFGH")]
    [InlineData(@"C:\Users\anna\Downloads\ITCC-Setup-0.4.0_itcc.vcom.co.za_ABCD-EFGH (1).msi", "https://itcc.vcom.co.za", "ABCD-EFGH")]
    [InlineData("ITCC-Setup-0.4.0 itcc.vcom.co.za abcd-efgh.msi", "https://itcc.vcom.co.za", "ABCD-EFGH")]
    [InlineData("ITCC-Setup-0.5.2-beta.1_ITCC.Example.com_K7MN2P9Q.msi", "https://itcc.example.com", "K7MN-2P9Q")]
    [InlineData("/tmp/ITCC-Setup-1.0.0_itcc.example_WXYZ-2345.msi", "https://itcc.example", "WXYZ-2345")]
    public void A_downloaded_name_gives_the_server_and_the_code(string path, string server, string code)
    {
        var got = MsiFileName.Parse(path);
        Assert.NotNull(got);
        Assert.Equal(server, got.Value.Server);
        Assert.Equal(code, got.Value.Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"C:\setup\ITCC-Setup-0.4.0.msi")]                       // the plain build: installed, not enrolled
    [InlineData("ITCC-Setup-0.4.0_itcc.vcom.co.za.msi")]                 // no code
    [InlineData("ITCC-Setup-0.4.0_localhost_ABCD-EFGH.msi")]             // a host without a dot
    [InlineData("ITCC-Setup-0.4.0_itcc.vcom.co.za_ABCD-EFG0.msi")]       // 0 is not in ITCC's code alphabet
    [InlineData("ITCC-Setup-0.4.0_itcc.vcom.co.za_ABCD-EFGHJ.msi")]      // nine letters
    [InlineData("ITCC-Setup-0.4.0_itcc.vcom.co.za_ABCD-EFGH.msi.exe")]
    [InlineData("Other-0.4.0_itcc.vcom.co.za_ABCD-EFGH.msi")]
    [InlineData("ITCC-Setup-0.4.0_-bad.example_ABCD-EFGH.msi")]          // a label may not start with a hyphen
    public void Names_without_a_server_and_code_give_nothing(string? path) => Assert.Null(MsiFileName.Parse(path));
}
