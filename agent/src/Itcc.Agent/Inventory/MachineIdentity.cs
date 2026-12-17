// What the PC tells the server about itself at enrolment: name, BIOS serial, network card addresses and Windows
// edition/build. The basic (non-Windows) version reads what the system offers and leaves the rest empty.
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Itcc.Agent.Inventory;

public interface IMachineIdentity
{
    string Hostname { get; }
    /// <summary>Empty when it could not be read (the server accepts an empty string; it never gets an invented one).</summary>
    string BiosSerial { get; }
    IReadOnlyList<string> Macs { get; }
    string OsEdition { get; }
    string OsBuild { get; }
}

public class BasicMachineIdentity : IMachineIdentity
{
    public virtual string Hostname => Environment.MachineName;

    public virtual string BiosSerial
    {
        get
        {
            // Linux keeps it here, readable by root only; anything else: not known.
            try { return File.Exists("/sys/class/dmi/id/product_serial") ? File.ReadAllText("/sys/class/dmi/id/product_serial").Trim() : ""; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
        }
    }

    public IReadOnlyList<string> Macs => PhysicalMacs();

    public virtual string OsEdition => Trim(RuntimeInformation.OSDescription, 100);

    public virtual string OsBuild => Trim(Environment.OSVersion.Version.ToString(), 40);

    /// <summary>MAC addresses of the real network cards (no loopback/tunnel), as AA:BB:CC:DD:EE:FF, at most 32.</summary>
    public static IReadOnlyList<string> PhysicalMacs()
    {
        var list = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var bytes = nic.GetPhysicalAddress().GetAddressBytes();
            if (bytes.Length != 6 || bytes.All(b => b == 0)) continue;
            var mac = string.Join(':', bytes.Select(b => b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
            if (!list.Contains(mac)) list.Add(mac);
        }
        return list.Take(32).ToList();
    }

    protected static string Trim(string s, int max) => s.Length <= max ? s : s[..max];
}
