// itcc-host.exe: the "ITCC Host" Windows service. It only starts the agent and swaps/rolls back its versions
// (HostWorker). Options: --program-dir (default: this exe's folder), --data-dir (default C:\ProgramData\ITCC).
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Itcc.Host;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? Arg(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        if (args.Contains("version")) { Console.WriteLine($"itcc-host {typeof(Program).Assembly.GetName().Version?.ToString(3)}"); return 0; }
        var programDir = Path.GetFullPath(Arg("--program-dir") ?? AppContext.BaseDirectory);
        var dataDirArg = Arg("--data-dir");
        var dataDir = Path.GetFullPath(dataDirArg ?? (OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ITCC")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "itcc")));

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
        builder.Services.AddWindowsService(o => o.ServiceName = "ITCC Host");
        builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.UseUtcTimestamp = true; o.TimestampFormat = "yyyy-MM-ddTHH:mm:ssZ "; });
        builder.Services.AddHostedService(sp => new HostWorker(programDir, dataDir, dataDirArg, sp.GetRequiredService<ILogger<HostWorker>>()));
        using var host = builder.Build();
        await host.RunAsync();
        return 0;
    }
}
