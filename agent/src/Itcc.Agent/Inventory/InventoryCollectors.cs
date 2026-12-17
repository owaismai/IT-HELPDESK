// Picks the collectors for the system the agent runs on: the real Windows collectors (WMI + registry) on Windows,
// otherwise the honest "not measured" set.
using Itcc.Agent.Inventory.Windows;

namespace Itcc.Agent.Inventory;

public static class InventoryCollectors
{
    /// <param name="updates">The updates section shared with the wu.* tools (AgentParts); null = its own.</param>
    /// <param name="waitForUpdateSearch">Wait for the Windows Update search (the inventory command) instead of reporting it as running.</param>
    public static IReadOnlyList<IInventoryCollector> ForThisMachine(Updates.UpdatesInventory? updates = null, bool waitForUpdateSearch = false) =>
        OperatingSystem.IsWindows() ? WindowsCollectors.All(updates, waitForUpdateSearch) : FakeCollectors.NotMeasuredHere();

    /// <summary>Installed hotfixes on Windows; "not measured" elsewhere.</summary>
    public static System.Text.Json.Nodes.JsonNode? Hotfixes() =>
        OperatingSystem.IsWindows() ? WindowsCollectors.Hotfixes() : NotMeasured.Because("hotfixes are read only on Windows");

    public static IStatusProvider StatusForThisMachine() =>
        OperatingSystem.IsWindows() ? new WindowsStatusProvider() : new BasicStatusProvider();

    public static IMachineIdentity IdentityForThisMachine() =>
        OperatingSystem.IsWindows() ? new WindowsMachineIdentity() : new BasicMachineIdentity();
}
