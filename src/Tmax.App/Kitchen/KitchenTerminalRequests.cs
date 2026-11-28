using System.Collections.Concurrent;
using Tmax.App.Rpc;
using Tmax.Core.Pty;

namespace Tmax.App.Kitchen;

public sealed class KitchenTerminalRequests
{
    private readonly RpcServer _rpc;
    private readonly PtyManager _pty;
    private readonly ConcurrentDictionary<string, PendingRequest> _pending = new();

    public KitchenTerminalRequests(RpcServer rpc, PtyManager pty)
    {
        _rpc = rpc;
        _pty = pty;
        rpc.Handle("kitchen:claimTerminal", (args, _) =>
            Task.FromResult<object?>(Claim(args.Get<string>(0))));
        rpc.Handle("kitchen:completeTerminal", (args, _) =>
            Task.FromResult<object?>(Complete(args.Get<string>(0), args.Get<string>(1), args.Opt<string>(2))));
    }

    public async Task<string> OpenAsync(string cwd, string? command, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cwd) || !Path.IsPathFullyQualified(cwd) || !Directory.Exists(cwd))
            throw new ArgumentException("An existing absolute native working directory is required.");
        if (!_rpc.HasClients)
            throw new InvalidOperationException("No tmax window is connected.");

        var request = new PendingRequest(Path.GetFullPath(cwd));
        _pending[request.Id] = request;
        try
        {
            _rpc.Broadcast("kitchen:openTerminal", request.Id);
            try
            {
                await request.Claimed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            catch (TimeoutException)
            {
                lock (request)
                {
                    if (request.ClaimToken is null) request.Expired = true;
                }
                if (request.Expired) throw new InvalidOperationException("No tmax window accepted the terminal request.");
            }

            string? error;
            try
            {
                error = await request.Completed.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException("The terminal outcome is unknown: the window did not confirm it. Do not retry automatically.");
            }
            if (error is not null) throw new InvalidOperationException($"Terminal was not confirmed: {error}");

            if (command is not null)
            {
                var session = _pty.Get(request.PaneId);
                if (session is null || session.HasExited)
                    throw new InvalidOperationException("The terminal opened but exited before the command could be sent.");
                await session.WriteAsync(command + "\r", ct);
            }
            return request.PaneId;
        }
        finally
        {
            lock (request) request.Expired = true;
            _pending.TryRemove(request.Id, out _);
        }
    }

    private object? Claim(string id)
    {
        if (!_pending.TryGetValue(id, out var request)) return null;
        lock (request)
        {
            if (request.Expired || request.ClaimToken is not null) return null;
            request.ClaimToken = Guid.NewGuid().ToString("N");
            request.Claimed.TrySetResult();
            return new { request.Cwd, request.PaneId, claimToken = request.ClaimToken };
        }
    }

    private bool Complete(string id, string claimToken, string? error)
    {
        if (!_pending.TryGetValue(id, out var request)) return false;
        lock (request)
        {
            if (request.Expired || request.ClaimToken is null || request.ClaimToken != claimToken) return false;
            if (error is null)
            {
                var session = _pty.Get(request.PaneId);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (session is null || !string.Equals(session.Info.Cwd, request.Cwd, comparison))
                    error = "The requested terminal and working directory could not be verified.";
            }
            return request.Completed.TrySetResult(error);
        }
    }

    private sealed class PendingRequest(string cwd)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string PaneId { get; } = $"kitchen-{Guid.NewGuid():N}";
        public string Cwd { get; } = cwd;
        public string? ClaimToken { get; set; }
        public bool Expired { get; set; }
        public TaskCompletionSource Claimed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
