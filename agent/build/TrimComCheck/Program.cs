// TrimComCheck <linked folder>: compares every [ComImport] interface in the trimmed assemblies of a publish (obj/.../linked) with the
// same interface in the original runtime packs (NuGet cache, same framework version) and fails when one kept only SOME of its methods.
// A COM interface is a vtable: a dropped method shifts every slot after it, and a call lands on another method. Agent 0.6.0
// (ComTypes.IPersistFile.Save ran GetClassID) and 0.6.1 (ComTypes.ITypeInfo in the `dynamic` binder, an access violation) both
// stopped at start on the canary PC that way (11 Dec 2026). An interface with no method kept is fine: nothing calls it.
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

if (args.Length != 1 || !Directory.Exists(args[0])) { Console.Error.WriteLine("usage: TrimComCheck <obj/.../linked folder>"); return 2; }
var linked = args[0];
var coreVersion = FileVersionInfo.GetVersionInfo(Path.Combine(linked, "System.Private.CoreLib.dll")).FileVersion;
var cache = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } p ? p
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
var packs = new[] { "microsoft.netcore.app.runtime.win-x64", "microsoft.windowsdesktop.app.runtime.win-x64" }
    .Where(n => Directory.Exists(Path.Combine(cache, n)))
    .SelectMany(n => Directory.GetDirectories(Path.Combine(cache, n)))
    .Select(d => Path.Combine(d, "runtimes", "win-x64", "lib", "net10.0"))
    .Where(Directory.Exists).ToList();
var netcore = packs.FirstOrDefault(d => File.Exists(Path.Combine(d, "System.Private.CoreLib.dll"))
    && FileVersionInfo.GetVersionInfo(Path.Combine(d, "System.Private.CoreLib.dll")).FileVersion == coreVersion);
if (netcore is null) { Console.Error.WriteLine($"TrimComCheck: no runtime pack with CoreLib {coreVersion} under {cache}"); return 2; }
var version = Path.GetFileName(Path.GetFullPath(Path.Combine(netcore, "..", "..", "..", "..")));
var refs = packs.Where(d => d.Contains(Path.DirectorySeparatorChar + version + Path.DirectorySeparatorChar)).ToList();

int kept = 0, bad = 0;
foreach (var file in Directory.GetFiles(linked, "*.dll"))
{
    var original = refs.Select(r => Path.Combine(r, Path.GetFileName(file))).FirstOrDefault(File.Exists);
    if (original is null) continue;                                    // ITCC's own or a NuGet assembly: not trimmed
    var before = ComInterfaces(original);
    foreach (var (name, count) in ComInterfaces(file))
    {
        kept++;
        if (count > 0 && before.TryGetValue(name, out var all) && count < all)
        {
            bad++;
            Console.Error.WriteLine($"TrimComCheck: {Path.GetFileName(file)} {name} keeps {count} of its {all} methods (keep it whole in src/ComInterop.trim.xml)");
        }
    }
}
Console.WriteLine($"TrimComCheck: {kept} framework COM interfaces in {linked}, {bad} cut short (runtime {version})");
return bad == 0 ? 0 : 1;

static Dictionary<string, int> ComInterfaces(string file)
{
    var result = new Dictionary<string, int>();
    using var pe = new PEReader(File.OpenRead(file));
    if (!pe.HasMetadata) return result;
    var md = pe.GetMetadataReader();
    foreach (var h in md.TypeDefinitions)
    {
        var t = md.GetTypeDefinition(h);
        if ((t.Attributes & TypeAttributes.Interface) == 0 || (t.Attributes & TypeAttributes.Import) == 0) continue;
        var name = md.GetString(t.Namespace) + "." + md.GetString(t.Name);
        for (var outer = t.GetDeclaringType(); !outer.IsNil; outer = md.GetTypeDefinition(outer).GetDeclaringType())
            name = md.GetString(md.GetTypeDefinition(outer).Name) + "+" + name;
        result[name] = t.GetMethods().Count;
    }
    return result;
}
