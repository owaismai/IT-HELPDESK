// The Windows AppUserModelID of ITCC Support (10 Dec 2026): set on the helper process (its windows) and on the Start menu shortcut
// (the agent's StartMenuEntry and the MSI), so a pinned "ITCC Support" taskbar icon and the ITCC Support window are one button.
namespace Itcc.Shared.Helper;

public static class HelperAppId
{
    public const string Value = "GOLDNET.ITCC.Support";
}
