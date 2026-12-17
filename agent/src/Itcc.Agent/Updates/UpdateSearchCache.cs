// The Windows Update search behind the inventory's "updates" section. A WUA search goes online and can take minutes, and the
// inventory is collected inside the heartbeat, so the search runs in the background: the collector starts one when the last
// is older than SearchEvery (6 h) and reports the last good result meanwhile ("not measured" until the first one ends). A
// search is capped at 10 minutes; one that runs over is reported as failed and left to finish on its own thread (WUA cannot be
// stopped part way), and no new search starts while it still runs. wu.scan asks for a fresh search through SearchNowAsync;
// wu.download / install / hide mark the result stale so the next collection searches again.
using Itcc.Shared;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Updates;

public sealed class UpdateSearchOptions
{
    public TimeSpan SearchEvery { get; init; } = TimeSpan.FromHours(6);
    public TimeSpan RetryAfterFailure { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan Cap { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>"10 minutes" (or "0.2 s" for a test's short cap).</summary>
    public string CapText => Cap.TotalMinutes >= 1
        ? Cap.TotalMinutes.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " minutes"
        : Cap.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " s";
}

/// <summary>What the cache holds: the last good search (if any), and how the latest attempt went.</summary>
public sealed record UpdateSearchState(UpdateSearch? Last, string? Error, DateTimeOffset? FailedAt, bool Running, DateTimeOffset? StartedAt);

public sealed class UpdateSearchCache(IUpdateProbe? probe, IClock clock, ILogger logger, UpdateSearchOptions? options = null)
{
    private readonly UpdateSearchOptions _options = options ?? new UpdateSearchOptions();
    private readonly object _gate = new();
    private UpdateSearch? _last;
    private string? _error;
    private DateTimeOffset? _failedAt;
    private Task<UpdateSearchState>? _running;
    private DateTimeOffset? _startedAt;
    private Task? _overrun;            // a search that ran past the cap and still holds WUA
    private bool _stale;

    public IUpdateProbe? Probe => probe;
    public UpdateSearchOptions Options => _options;

    public UpdateSearchState Current()
    {
        lock (_gate) return new UpdateSearchState(_last, _error, _failedAt, _running is { IsCompleted: false }, _startedAt);
    }

    /// <summary>The next collection searches again (after a download, install or hide changed what is pending).</summary>
    public void MarkStale()
    {
        lock (_gate) _stale = true;
    }

    /// <summary>Starts a background search when none is running and the last one is old (or failed long enough ago). Never blocks.</summary>
    public void StartIfDue()
    {
        if (probe is null) return;
        lock (_gate)
        {
            if (_running is { IsCompleted: false } || _overrun is { IsCompleted: false }) return;
            var now = clock.UtcNow;
            bool due;
            if (_stale) due = true;
            else if (_failedAt is { } failed) due = now - failed >= _options.RetryAfterFailure;     // the latest attempt failed
            else due = _last is null || now - _last.SearchedAt >= _options.SearchEvery;
            if (!due) return;
            _running = RunLocked(CancellationToken.None);
        }
    }

    /// <summary>A fresh search now (wu.scan, the inventory command): joins one already running instead of starting a second.</summary>
    public Task<UpdateSearchState> SearchNowAsync(CancellationToken ct)
    {
        if (probe is null) return Task.FromResult(new UpdateSearchState(null, "Windows Update exists only on Windows", clock.UtcNow, false, null));
        Task<UpdateSearchState> task;
        lock (_gate)
        {
            if (_running is { IsCompleted: false } running) task = running;
            else if (_overrun is { IsCompleted: false })
                return Task.FromResult(new UpdateSearchState(_last, $"an earlier Windows Update search is still running after the {_options.CapText} cap", _failedAt, true, _startedAt));
            else task = _running = RunLocked(ct);
        }
        return task.WaitAsync(ct);
    }

    private Task<UpdateSearchState> RunLocked(CancellationToken ct)
    {
        _startedAt = clock.UtcNow;
        _stale = false;
        return RunAsync(ct);
    }

    private async Task<UpdateSearchState> RunAsync(CancellationToken ct)
    {
        await Task.Yield();             // the caller holds the lock: run the rest after it is released
        var search = Task.Factory.StartNew(() => probe!.Search(hidden: false), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            var found = await search.WaitAsync(_options.Cap, ct);
            lock (_gate)
            {
                _last = found;
                _error = null;
                _failedAt = null;
            }
            logger.LogInformation("Windows Update search: {Count} updates pending", found.Updates.Count);
        }
        catch (TimeoutException)
        {
            Fail($"the Windows Update search took longer than {_options.CapText} (left running; not searched again until it ends)");
            lock (_gate) _overrun = search;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_gate) _overrun = search;
            throw;
        }
        catch (Exception e)
        {
            Fail("Windows Update search failed: " + Describe(e));
        }
        lock (_gate) return new UpdateSearchState(_last, _error, _failedAt, false, _startedAt);     // this search has ended
    }

    private void Fail(string error)
    {
        logger.LogWarning("{Error}", error);
        lock (_gate)
        {
            _error = error;
            _failedAt = clock.UtcNow;
        }
    }

    /// <summary>A WUA failure as "0x8024402C WU_E_...: text"; anything else as its type and message.</summary>
    public static string Describe(Exception e) => e switch
    {
        WuaException w => w.Describe(),
        _ when (e.HResult & 0xFFFF0000) is 0x80240000 or 0x80070000 or 0x80072000 or 0x80244000 or 0x80246000 => WuaErrors.Describe(e.HResult, e.Message),
        _ => $"{e.GetType().Name}: {e.Message}",
    };
}
