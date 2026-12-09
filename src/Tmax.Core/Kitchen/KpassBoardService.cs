using System.ComponentModel;
using System.Text.Json;
using Tmax.Core.Platform;

namespace Tmax.Core.Kitchen;

/// <summary>Runs <c>executable args</c> and returns stdout; throws like <see cref="ProcessRunner"/> on failure.</summary>
public delegate Task<string> KpassRunner(string executable, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct);

public sealed record KpassBoardOptions
{
    /// <summary>Delay between snapshots while the last one was ok.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Slower retry while kpass is missing or failing, so a missing kitchen costs next to nothing.</summary>
    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Polling continues this long after the last <see cref="KpassBoardService.WatchAsync"/> call.</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan ProcessTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Polls <c>kpass board snapshot</c> while a UI needs it. Viewers renew a lease via <see cref="WatchAsync"/>; once it
/// lapses (or <see cref="Unwatch"/> is called) polling stops, so nothing runs without a visible Sessions tab.
/// </summary>
public sealed class KpassBoardService : IDisposable
{
    private static readonly string[] SnapshotArgs = ["board", "snapshot"];
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly Func<KpassRuntimeResolution> _resolve;
    private readonly KpassRunner _run;
    private readonly KpassBoardOptions _options;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly CancellationTokenSource _disposed = new();
    private readonly Lock _lock = new();
    private DateTimeOffset _leaseUntil = DateTimeOffset.MinValue;
    private bool _polling;
    private KpassBoardResult? _latest;
    private string? _latestFingerprint;

    public KpassBoardService(Func<KpassRuntimeResolution> resolve, KpassRunner? run = null, KpassBoardOptions? options = null)
    {
        _resolve = resolve;
        _run = run ?? RunProcessAsync;
        _options = options ?? new KpassBoardOptions();
    }

    /// <summary>Raised when a snapshot differs from the previous one (the generation time is ignored).</summary>
    public event Action<KpassBoardResult>? Changed;

    public KpassBoardResult? Latest
    {
        get { lock (_lock) return _latest; }
    }

    public bool IsPolling
    {
        get { lock (_lock) return _polling; }
    }

    /// <summary>Keeps polling alive and returns the freshest known board (taking one snapshot if there is none yet).</summary>
    public async Task<KpassBoardResult> WatchAsync(CancellationToken ct = default)
    {
        bool started;
        lock (_lock)
        {
            _leaseUntil = DateTimeOffset.UtcNow + _options.Lease;
            started = !_polling;
            if (started)
            {
                _polling = true;
                _ = Task.Run(PollLoopAsync);
            }
        }
        // A cached board from before polling stopped may be stale, so a (re)start always takes a fresh snapshot.
        return started || Latest is null ? await RefreshAsync(ct).ConfigureAwait(false) : Latest;
    }

    public void Unwatch()
    {
        lock (_lock) _leaseUntil = DateTimeOffset.MinValue;
    }

    /// <summary>Takes one snapshot now. Calls are serialized, so only one kpass process runs at a time.</summary>
    public async Task<KpassBoardResult> RefreshAsync(CancellationToken ct = default)
    {
        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await TakeSnapshotAsync(ct).ConfigureAwait(false);
            Publish(result);
            return result;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<KpassBoardResult> TakeSnapshotAsync(CancellationToken ct)
    {
        var resolution = _resolve();
        if (resolution.ExecutablePath is not { } executable)
            return KpassBoardResult.Unavailable(resolution.Error ?? "kpass runtime not found.");
        try
        {
            var stdout = await _run(executable, SnapshotArgs, _options.ProcessTimeout, ct).ConfigureAwait(false);
            return KpassBoardParser.Parse(stdout);
        }
        catch (ProcessFailedException ex)
        {
            return KpassBoardResult.Unavailable(
                $"kpass board snapshot failed (exit {ex.ExitCode}){FirstLine(ex.Stderr)}. This kpass version may not support the board snapshot yet.");
        }
        catch (TimeoutException)
        {
            return KpassBoardResult.Unavailable("kpass board snapshot timed out.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return KpassBoardResult.Unavailable($"kpass could not be started: {ex.Message}");
        }
    }

    private static string FirstLine(string stderr)
    {
        var line = stderr.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return line is null ? "" : $": {line}";
    }

    private void Publish(KpassBoardResult result)
    {
        var fingerprint = JsonSerializer.Serialize(result with { GeneratedAt = null }, Web);
        lock (_lock)
        {
            _latest = result;
            if (fingerprint == _latestFingerprint) return;
            _latestFingerprint = fingerprint;
        }
        Changed?.Invoke(result);
    }

    private async Task PollLoopAsync()
    {
        var ct = _disposed.Token;
        try
        {
            while (!ct.IsCancellationRequested && StillLeased())
            {
                var delay = await SafeRefreshAsync(ct).ConfigureAwait(false);
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>One poll step; returns how long to wait before the next one. A broken resolver must not kill the loop.</summary>
    private async Task<TimeSpan> SafeRefreshAsync(CancellationToken ct)
    {
        try
        {
            var result = await RefreshAsync(ct).ConfigureAwait(false);
            return result.Status == KpassBoardStatus.Ok ? _options.PollInterval : _options.RetryInterval;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return _options.RetryInterval;
        }
    }

    /// <summary>Checked under the lock so a concurrent <see cref="WatchAsync"/> either extends the lease or restarts the loop.</summary>
    private bool StillLeased()
    {
        lock (_lock)
        {
            if (DateTimeOffset.UtcNow < _leaseUntil) return true;
            _polling = false;
            return false;
        }
    }

    public void Dispose()
    {
        _disposed.Cancel();
        _disposed.Dispose();
    }

    private static Task<string> RunProcessAsync(string executable, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
        ProcessRunner.RunAsync(executable, args, timeout: timeout, ct: ct);
}
