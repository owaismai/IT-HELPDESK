// Helpers for the helper/session tests, all over real named pipes (on Linux .NET makes them Unix sockets): FakeHelperUi
// (scripted consent answers, recorded toasts), FakeHelper (the real HelperConnection + UserStepExecutor with a
// FakeProcessRunner behind it, i.e. itcc-helper.exe without WinForms), HelperPair (an agent HelperPipeServer and a
// FakeHelper attached to it), RawHelperClient (speaks frames by hand, for the misbehaving-helper tests) and
// FakeUserSessions (sessions the test sets; "starting a helper" connects a FakeHelper in-process).
using System.IO.Pipes;
using System.Text.Json.Nodes;
using Itcc.Agent.Sessions;
using Itcc.Shared;
using Itcc.Shared.Helper;
using Microsoft.Extensions.Logging.Abstractions;

namespace Itcc.Agent.Tests;

public sealed class FakeHelperUi : IHelperUserInterface
{
    public sealed record Asked(string Title, string Text, TimeSpan Timeout);

    /// <summary>What the user "does": allow, deny or timeout; null = never answers (the dialog stays open).</summary>
    public string? Answer { get; set; } = ConsentAnswers.Allow;
    public List<Asked> Questions { get; } = [];
    public List<(string Title, string Text)> Toasts { get; } = [];

    public async Task<string> AskConsentAsync(string title, string text, TimeSpan timeout, CancellationToken ct)
    {
        lock (Questions) Questions.Add(new Asked(title, text, timeout));
        if (Answer is null) await Task.Delay(Timeout.Infinite, ct);
        return Answer!;
    }

    public void Notify(string title, string text)
    {
        lock (Toasts) Toasts.Add((title, text));
    }
}

public sealed class FakeHelper : IAsyncDisposable
{
    public required HelperConnection Connection { get; init; }
    public required Task Run { get; init; }
    public required FakeProcessRunner Runner { get; init; }
    public required TempDir Dir { get; init; }

    public static HelperIdentity Identity(UserSession session) =>
        new(session.Sid!, session.Username, "Test User " + session.SessionId, session.SessionId, "0.5.0-test");

    public static async Task<FakeHelper> ConnectAsync(string pipeName, HelperIdentity me, FakeHelperUi ui, FakeProcessRunner? runner = null, HelperConnectionOptions? options = null)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(10_000);
        var dir = new TempDir();
        runner ??= new FakeProcessRunner();
        var connection = new HelperConnection(pipe, me, ui, new UserStepExecutor(runner, dir.Combine("runs"), dir.Combine("usertemp")), options);
        var run = Task.Run(() => connection.RunAsync(CancellationToken.None));
        return new FakeHelper { Connection = connection, Run = run, Runner = runner, Dir = dir };
    }

    public async ValueTask DisposeAsync()
    {
        await Connection.DisposeAsync();
        try { await Run.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { /* it ends with the pipe */ }
        Dir.Dispose();
    }
}

public static class TestSessions
{
    public static UserSession Console(int id = 2, string sid = "S-1-5-21-1000-2000-3000-1001", string user = @"OFFICE\alex") => new(id, "Active", user, sid, true);
    public static UserSession Remote(int id = 3, string sid = "S-1-5-21-1000-2000-3000-1002", string user = @"OFFICE\sam") => new(id, "Active", user, sid, false);

    public static HelperPipeOptions FastPipe(TimeSpan? ping = null) => new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        AttachTimeout = TimeSpan.FromSeconds(5),
        PingEvery = ping ?? TimeSpan.FromSeconds(30),
        ConsentGrace = TimeSpan.FromSeconds(2),
        StepGrace = TimeSpan.FromSeconds(5),
        StaffTokenMinGap = TimeSpan.FromSeconds(3),
    };

    public static HelperHelloContext Hello(string server = "http://127.0.0.1:1/") => new(new Uri(server).GetLeftPart(UriPartial.Authority), 7, "0.5.0-test");
}

/// <summary>An agent pipe server for one session and (optionally) a FakeHelper attached to it.</summary>
public sealed class HelperPair : IAsyncDisposable
{
    public required HelperPipeServer Server { get; init; }
    public required Task ServerRun { get; init; }
    public FakeHelper? Helper { get; init; }
    public required FakeHelperUi Ui { get; init; }

    public static HelperPipeServer NewServer(UserSession session, StaffTokenHandler? staffToken = null, HelperPipeOptions? options = null, HelperHelloContext? hello = null) =>
        new(session, HelperPipeServer.NewPipeName(session.SessionId), hello ?? TestSessions.Hello(), staffToken ?? NoStaffTokens,
            SystemClock.Instance, NullLogger.Instance, options ?? TestSessions.FastPipe());

    public static Task<HelperMessage> NoStaffTokens(HelperPipeServer helper, string page, string id, CancellationToken ct) =>
        Task.FromResult(new HelperMessage { Type = HelperTypes.StaffToken, Id = id, Error = "no server in this test" });

    public static async Task<HelperPair> StartAsync(UserSession session, FakeHelperUi? ui = null, FakeProcessRunner? runner = null, StaffTokenHandler? staffToken = null,
        HelperPipeOptions? options = null, HelperIdentity? identity = null, HelperHelloContext? hello = null, SupportHandler? support = null, SupportHandler? cloud = null)
    {
        ui ??= new FakeHelperUi();
        var server = NewServer(session, staffToken, options, hello);
        server.Support = support;
        server.Cloud = cloud;
        server.ExpectClient(null);
        var run = Task.Run(() => server.RunAsync(CancellationToken.None));
        var helper = await FakeHelper.ConnectAsync(server.PipeName, identity ?? FakeHelper.Identity(session), ui, runner);
        await helper.Connection.Attached.WaitAsync(TimeSpan.FromSeconds(10));
        await server.AttachedTask.WaitAsync(TimeSpan.FromSeconds(10));
        return new HelperPair { Server = server, ServerRun = run, Helper = helper, Ui = ui };
    }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        try { await ServerRun.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
        if (Helper is not null) await Helper.DisposeAsync();
    }
}

/// <summary>A pipe client that speaks frames by hand (a helper that misbehaves, or a user process pretending to be one).</summary>
public sealed class RawHelperClient : IAsyncDisposable
{
    public NamedPipeClientStream Pipe { get; }
    private RawHelperClient(NamedPipeClientStream pipe) => Pipe = pipe;

    public static async Task<RawHelperClient> ConnectAsync(string pipeName)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(10_000);
        return new RawHelperClient(pipe);
    }

    public async Task<JsonObject?> ReadAsync() => await HelperFrames.ReadAsync(Pipe, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    public Task WriteAsync(JsonObject frame) => HelperFrames.WriteAsync(Pipe, frame, CancellationToken.None);
    public async Task WriteRawAsync(byte[] bytes) { await Pipe.WriteAsync(bytes); await Pipe.FlushAsync(); }

    /// <summary>A correct attached message for <paramref name="session"/>, proven with <paramref name="nonce"/>.</summary>
    public static JsonObject Attached(UserSession session, string nonce, string? sid = null, int? sessionId = null) => HelperMessages.ToJson(new HelperMessage
    {
        Type = HelperTypes.Attached, Sid = sid ?? session.Sid, Username = session.Username, DisplayName = "Test", SessionId = sessionId ?? session.SessionId,
        HelperVersion = "0.5.0-test", Hmac = HelperProof.Attached(nonce, sid ?? session.Sid!, sessionId ?? session.SessionId),
    });

    public async ValueTask DisposeAsync() => await Pipe.DisposeAsync();
}

/// <summary>Sessions set by the test; StartHelper connects a FakeHelper to the agent's pipe in-process (no Windows).</summary>
public sealed class FakeUserSessions : IUserSessions
{
    /// <summary>
    /// The "helper process" is this test process (the fake helper connects in-process), so its Id is this process's id: on
    /// Windows the agent checks GetNamedPipeClientProcessId against it and refuses any other (CI run 38045439391 failed with
    /// a made-up id: "the pipe closed before hello", which is the check working).
    /// </summary>
    public sealed class Process(FakeHelper helper) : IHelperProcess
    {
        public FakeHelper Helper { get; } = helper;
        public bool Killed { get; private set; }
        public int Id => Environment.ProcessId;
        public bool HasExited => Killed || Helper.Run.IsCompleted;
        public void Kill() { Killed = true; _ = Helper.DisposeAsync(); }
        public void Dispose() { }
    }

    public List<UserSession> Sessions { get; } = [];
    public List<Process> Started { get; } = [];
    public FakeHelperUi Ui { get; } = new();
    public FakeProcessRunner Runner { get; } = new();
    public string? Unavailable { get; set; }
    public bool FailStart { get; set; }

    public IReadOnlyList<UserSession> List() => [.. Sessions];

    public IHelperProcess StartHelper(UserSession session, string helperExe, string pipeName)
    {
        if (FailStart) throw new HelperLaunchException("CreateProcessAsUser failed (test)");
        var helper = FakeHelper.ConnectAsync(pipeName, FakeHelper.Identity(session), Ui, Runner).GetAwaiter().GetResult();
        var p = new Process(helper);
        Started.Add(p);
        return p;
    }
}
