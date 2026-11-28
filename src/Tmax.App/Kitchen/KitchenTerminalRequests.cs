using System.Collections.Concurrent;
using System.Text;
using Tmax.App.Rpc;
using Tmax.Core.Pty;

namespace Tmax.App.Kitchen;

public sealed class KitchenTerminalRequests
{
    private readonly RpcServer _rpc;
    private readonly PtyManager _pty;
    private readonly Func<PtyCreateOptions, ShellProfile, CancellationToken, Task<PtyInfo>> _createPty;
    private readonly ConcurrentDictionary<string, PendingRequest> _pending = new();

    public KitchenTerminalRequests(RpcServer rpc, PtyManager pty)
        : this(rpc, pty, pty.CreateTrustedAsync) { }

    internal KitchenTerminalRequests(RpcServer rpc, PtyManager pty,
        Func<PtyCreateOptions, ShellProfile, CancellationToken, Task<PtyInfo>> createPty)
    {
        _rpc = rpc;
        _pty = pty;
        _createPty = createPty;
        rpc.Handle("kitchen:claimTerminal", (args, _) =>
            Task.FromResult<object?>(Claim(args.Get<string>(0))));
        rpc.Handle("kitchen:completeTerminal", (args, _) =>
            Task.FromResult<object?>(Complete(args.Get<string>(0), args.Get<string>(1), args.Opt<string>(2))));
    }

    public async Task<string> OpenAsync(string cwd, string? mode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cwd) || !Path.IsPathFullyQualified(cwd) || !Directory.Exists(cwd))
            throw new ArgumentException("An existing absolute native working directory is required.");
        if (!_rpc.HasClients)
            throw new InvalidOperationException("No tmax window is connected.");

        cwd = Path.GetFullPath(cwd);
        var request = new PendingRequest(cwd, mode is null ? null : KitchenProfile(cwd, mode));
        _pending[request.Id] = request;
        var started = false;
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

            if (request.Profile is not null)
            {
                var session = _pty.Get(request.PaneId);
                if (session is null || session.HasExited)
                    throw new InvalidOperationException("The terminal opened but exited before the command could be sent.");
                await session.WriteRequiredAsync("\r", ct);
                started = true;
            }
            return request.PaneId;
        }
        finally
        {
            bool cleanup;
            lock (request)
            {
                request.Expired = true;
                cleanup = !request.Creating;
            }
            if (cleanup)
            {
                if (request.Profile is not null && !started) await AbandonAsync(request);
                else _pending.TryRemove(request.Id, out _);
            }
        }
    }

    public async Task<PtyInfo?> CreateKitchenPtyAsync(PtyCreateOptions options, CancellationToken ct)
    {
        var request = _pending.Values.FirstOrDefault(r => r.PaneId == options.Id && r.Profile is not null);
        if (request is null) return null;
        lock (request)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (request.Expired || request.ClaimToken is null || request.Creating || request.Created ||
                !string.Equals(options.Cwd, request.Cwd, comparison) || !string.IsNullOrEmpty(options.WslDistro))
                throw new InvalidOperationException("The kitchen terminal request is invalid or has expired.");
            request.Creating = true;
        }

        try
        {
            var info = await _createPty(options with { Cwd = request.Cwd, RequireCwd = true }, request.Profile!, ct);
            lock (request)
            {
                if (!request.Expired)
                {
                    request.Created = true;
                    return info;
                }
            }
            throw new InvalidOperationException("The kitchen terminal request expired during creation.");
        }
        finally
        {
            bool cleanup;
            lock (request)
            {
                request.Creating = false;
                cleanup = request.Expired;
            }
            if (cleanup) await AbandonAsync(request);
        }
    }

    public bool IsKitchenStartPending(string paneId) =>
        _pending.Values.Any(request => request.PaneId == paneId && request.Profile is not null);

    private async Task AbandonAsync(PendingRequest request)
    {
        if (_pty.Get(request.PaneId) is { } session) await session.DisposeAsync();
        _pending.TryRemove(request.Id, out _);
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
                if (session is null || !string.Equals(session.Info.Cwd, request.Cwd, comparison) ||
                    (request.Profile is not null && (!request.Created || request.Creating ||
                        !string.Equals(session.Info.ShellPath, request.Profile.Path, comparison))))
                    error = "The requested terminal and working directory could not be verified.";
            }
            return request.Completed.TrySetResult(error);
        }
    }

    private static ShellProfile KitchenProfile(string cwd, string mode)
    {
        var root = Environment.GetEnvironmentVariable("TMAX_KITCHEN_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "GizmosKitchen");
        if (!Path.IsPathFullyQualified(root))
            throw new ArgumentException("The kitchen installation root must be absolute.");
        root = Path.GetFullPath(root);
        var shim = Path.Combine(root, "bin", "kitchen.ps1");
        if (!File.Exists(shim))
            throw new InvalidOperationException("The kitchen launcher is not installed at the configured root.");

        var exe = OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var worktreePrefix = Path.EndsInDirectorySeparator(cwd) ? cwd : cwd + Path.DirectorySeparatorChar;
        var pwsh = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => dir.Trim('"'))
            .Where(Path.IsPathFullyQualified)
            .Select(dir => Path.Combine(Path.GetFullPath(dir), exe))
            .FirstOrDefault(path => !path.StartsWith(worktreePrefix, comparison) && File.Exists(path))
            ?? throw new InvalidOperationException("PowerShell 7 (pwsh) was not found on an absolute PATH entry.");
        static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
        var modeArg = mode switch
        {
            "auto" => "",
            "dev" => " dev",
            "release" => " release",
            _ => throw new ArgumentException("Mode must be auto, dev or release."),
        };
        var command = $"$null = [Console]::ReadLine(); & {Literal(pwsh)} -NoProfile -File {Literal(shim)}{modeArg} -WorktreePath {Literal(cwd)}";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        return new ShellProfile("kitchen", "Kitchen", pwsh, ["-NoLogo", "-NoProfile", "-NoExit", "-EncodedCommand", encoded]);
    }

    private sealed class PendingRequest(string cwd, ShellProfile? profile)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string PaneId { get; } = $"kitchen-{Guid.NewGuid():N}";
        public string Cwd { get; } = cwd;
        public ShellProfile? Profile { get; } = profile;
        public bool Creating { get; set; }
        public bool Created { get; set; }
        public string? ClaimToken { get; set; }
        public bool Expired { get; set; }
        public TaskCompletionSource Claimed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
