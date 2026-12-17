// /download/windows/latest.json as the setup reads it (the server's agent_builds module writes it): the released version and the
// sha256 and size of each program. Also built into the agent tests (linked), so it stays plain .NET Framework and .NET code.
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace Itcc.Setup;

[DataContract]
internal sealed class LatestFile
{
    [DataMember(Name = "name")] public string Name { get; set; } = "";
    [DataMember(Name = "sha256")] public string Sha256 { get; set; } = "";
    [DataMember(Name = "size")] public long Size { get; set; }
}

[DataContract]
internal sealed class Latest
{
    [DataMember(Name = "version")] public string Version { get; set; } = "";
    [DataMember(Name = "files")] public List<LatestFile> Files { get; set; } = new();

    /// <summary>The three programs every release must carry.</summary>
    public static readonly string[] Programs = { "itcc-agent.exe", "itcc-host.exe", "itcc-helper.exe" };

    /// <summary>Version order (0.10.0 after 0.9.0); text that is no version compares as text.</summary>
    public static int Compare(string a, string b) =>
        System.Version.TryParse(a, out var va) && System.Version.TryParse(b, out var vb) ? va.CompareTo(vb) : string.CompareOrdinal(a, b);

    public static Latest Parse(string json)
    {
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var l = (Latest?)new DataContractJsonSerializer(typeof(Latest)).ReadObject(ms) ?? throw new InvalidDataException("empty answer");
        if (!Regex.IsMatch(l.Version ?? "", "^[0-9]+(\\.[0-9]+){1,3}$")) throw new InvalidDataException($"bad version '{l.Version}'");
        foreach (var need in Programs)
        {
            var f = l.Files?.FirstOrDefault(x => x.Name == need) ?? throw new InvalidDataException($"the release has no {need}");
            if (!Regex.IsMatch(f.Sha256 ?? "", "^[0-9a-f]{64}$") || f.Size <= 0) throw new InvalidDataException($"{need}: bad sha256 or size");
        }
        return l;
    }
}

