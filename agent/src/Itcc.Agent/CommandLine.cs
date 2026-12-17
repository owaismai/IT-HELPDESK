// Reads `itcc-agent <command> --option value --flag` arguments. Unknown options are refused rather than ignored, so a
// typing mistake in the installer never passes silently.
namespace Itcc.Agent;

public sealed class CommandLine
{
    public string Command { get; }
    private readonly Dictionary<string, string?> _options;

    private CommandLine(string command, Dictionary<string, string?> options)
    {
        Command = command;
        _options = options;
    }

    /// <param name="flags">Options that take no value (e.g. --insecure-dev-key).</param>
    public static CommandLine Parse(string[] args, IReadOnlySet<string> allowed, IReadOnlySet<string> flags)
    {
        var command = args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal) ? "run" : args[0].ToLowerInvariant();
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var i = command == "run" && (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal)) ? 0 : 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"unexpected argument '{arg}'");
            var name = arg[2..];
            string? value = null;
            var eq = name.IndexOf('=');
            if (eq >= 0) { value = name[(eq + 1)..]; name = name[..eq]; }
            if (!allowed.Contains(name) && !flags.Contains(name)) throw new ArgumentException($"unknown option --{name}");
            if (flags.Contains(name))
            {
                options[name] = value ?? "true";
                continue;
            }
            if (value is null)
            {
                if (i + 1 >= args.Length) throw new ArgumentException($"--{name} needs a value");
                value = args[++i];
            }
            options[name] = value;
        }
        return new CommandLine(command, options);
    }

    public string? Get(string name) => _options.GetValueOrDefault(name);

    public bool Has(string name) => _options.ContainsKey(name);

    public string Require(string name) => Get(name) is { Length: > 0 } v ? v : throw new ArgumentException($"--{name} is required");
}
