using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Tmax.App.Rpc;
using Tmax.Core.AiSessions;
using Tmax.Core.Platform;
using Tmax.Core.Pty;

namespace Tmax.App.Kitchen;

public sealed class KitchenTerminalRequests
{
    private static readonly Regex CwdReport = new(
        @"\x1b\](?:7;file://(?<host>[^/]*)(?<uri>/[^\x07\x1b]*)|9;9;(?<path>[^\x07\x1b]+))(?:\x07|\x1b\\)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex PromptStart = new(
        @"\x1b\]133;A(?:;[^\x07\x1b]*)?(?:\x07|\x1b\\)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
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
            else
            {
                await VerifyWorkingDirectoryAsync(request, ct);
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

    internal Task<PtyInfo> ResumeAsync(PtyCreateOptions options, KitchenResume resume, CancellationToken ct)
    {
        if (!Guid.TryParseExact(resume.SessionId, "D", out _))
            throw new ArgumentException("An exact Kitchen session UUID is required.");
        if (!string.IsNullOrEmpty(options.WslDistro))
            throw new ArgumentException("Kitchen resume requires a native terminal.");
        if (string.IsNullOrWhiteSpace(resume.WorktreePath) ||
            !Path.IsPathFullyQualified(resume.WorktreePath) || !Directory.Exists(resume.WorktreePath))
            throw new ArgumentException("The Kitchen working directory no longer exists.");
        var root = InstallationRoot();
        if (!Directory.Exists(Path.Combine(root, "user", "copilot", "session-state", resume.SessionId)))
            throw new InvalidOperationException($"Kitchen session {resume.SessionId} is not present in the shared local session store.");
        var ended = KitchenLiveRegistry.IsEnded(Path.Combine(root, "live-sessions"), resume.SessionId);
        if (ended is null)
            throw new InvalidOperationException($"Cannot determine whether Kitchen session {resume.SessionId} is running.");
        if (!ended.Value)
            throw new InvalidOperationException($"Kitchen session {resume.SessionId} is already running.");
        var cwd = Path.GetFullPath(resume.WorktreePath);
        return _createPty(options with { Cwd = cwd, RequireCwd = true, Env = null },
            KitchenProfile(cwd, resume.Mode, resume.SessionId), ct);
    }

    public bool IsTerminalStartPending(string paneId) =>
        _pending.Values.Any(request => request.PaneId == paneId);

    private async Task VerifyWorkingDirectoryAsync(PendingRequest request, CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(5))
        {
            var session = _pty.Get(request.PaneId);
            if (session is null || session.HasExited)
                throw new InvalidOperationException("The terminal exited before its working directory could be verified.");
            var output = session.Output.Snapshot();
            var prompts = PromptStart.Matches(output);
            if (prompts.Count > 0)
            {
                var prompt = prompts[^1];
                var previousPromptEnd = prompts.Count > 1 ? prompts[^2].Index + prompts[^2].Length : 0;
                var matches = CwdReport.Matches(output[..prompt.Index]);
                if (matches.Count == 0 || matches[^1].Index < previousPromptEnd)
                {
                    await Task.Delay(50, ct);
                    continue;
                }
                var match = matches[^1];
                var host = match.Groups["host"].Value;
                var reported = match.Groups["path"].Value;
                var isUri = match.Groups["uri"].Success;
                var requestedHost = UncHost(request.Cwd);
                if (isUri)
                {
                    reported = match.Groups["uri"].Value;
                    var local = host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                        host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
                    if (OperatingSystem.IsWindows())
                    {
                        if (requestedHost is not null && host.Equals(requestedHost, StringComparison.OrdinalIgnoreCase))
                            reported = "//" + host + reported;
                        else if (!local)
                            throw new InvalidOperationException("The terminal reported a working directory on another host.");
                        else if (reported.Length > 2 && reported[0] == '/' && reported[2] == ':') reported = reported[1..];
                        else if (reported.StartsWith("///")) reported = reported[1..];
                        reported = reported.Replace('/', '\\');
                    }
                    else if (!local)
                        throw new InvalidOperationException("The terminal reported a working directory on another host.");
                }

                var decoded = isUri ? Uri.UnescapeDataString(reported) : reported;
                // Reject foreign UNC hosts textually, before any file system access could reach the network.
                if (OperatingSystem.IsWindows() && new[] { reported, decoded }.Any(p =>
                        UncHost(p) is { } h && !h.Equals(requestedHost, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("The terminal reported a working directory on another host.");

                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (isUri && decoded != reported && Directory.Exists(reported) && Directory.Exists(decoded) &&
                    !SameDirectory(reported, decoded, comparison))
                    throw new InvalidOperationException("The terminal reported an ambiguous working directory URI.");
                if (SameDirectory(reported, request.Cwd, comparison) ||
                    (isUri && !Directory.Exists(reported) && SameDirectory(decoded, request.Cwd, comparison)))
                    return;
                throw new InvalidOperationException("The terminal opened, but its reported working directory differs from the requested directory.");
            }
            await Task.Delay(50, ct);
        }
        throw new InvalidOperationException("The terminal opened, but its working directory could not be verified. Inspect it before retrying.");
    }

    private static string? UncHost(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        path = path.Replace('/', '\\');
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[8..];
        else if (path.Length < 3 || !path.StartsWith(@"\\") || path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\"))
            return null;
        var end = path.IndexOf('\\', 2);
        return end < 0 ? path[2..] : path[2..end];
    }

    private static bool SameDirectory(string reported, string requested, StringComparison comparison)
    {
        if (string.Equals(Path.TrimEndingDirectorySeparator(reported), Path.TrimEndingDirectorySeparator(requested), comparison))
            return true;
        return Path.IsPathFullyQualified(reported) && Directory.Exists(reported) &&
            string.Equals(PathGuard.ResolveDirectory(reported), PathGuard.ResolveDirectory(requested), comparison);
    }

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
            return new { request.Cwd, request.PaneId, claimToken = request.ClaimToken, kitchenStart = request.Profile is not null };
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

    private static string InstallationRoot()
    {
        var root = Environment.GetEnvironmentVariable("TMAX_KITCHEN_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "GizmosKitchen");
        if (!Path.IsPathFullyQualified(root))
            throw new ArgumentException("The kitchen installation root must be absolute.");
        return Path.GetFullPath(root);
    }

    private static ShellProfile KitchenProfile(string cwd, string mode, string? resumeSessionId = null)
    {
        var root = InstallationRoot();
        var shim = Path.Combine(root, "bin", "kitchen.ps1");
        if (!File.Exists(shim))
            throw new InvalidOperationException("The kitchen launcher is not installed at the configured root.");

        var exe = OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";
        var worktree = PathGuard.ResolveDirectory(cwd);
        string? pwsh = null;
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = entry.Trim('"');
            if (!Path.IsPathFullyQualified(dir) || !File.Exists(Path.Combine(dir, exe))) continue;
            // Resolve directory and executable links so an alias cannot point back into the worktree.
            var resolvedDir = PathGuard.ResolveDirectory(dir);
            var target = Path.Combine(resolvedDir, exe);
            target = new FileInfo(target).ResolveLinkTarget(true)?.FullName ?? target;
            if (PathGuard.MayBeWithin(cwd, dir) || PathGuard.MayBeWithin(worktree, resolvedDir) ||
                PathGuard.MayBeWithin(worktree, PathGuard.ResolveDirectory(Path.GetDirectoryName(target)!)) ||
                !File.Exists(target))
                continue;
            pwsh = Path.Combine(Path.GetFullPath(dir), exe);
            break;
        }
        if (pwsh is null)
            throw new InvalidOperationException("PowerShell 7 (pwsh) was not found on an absolute PATH entry.");
        static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
        var modeArg = mode switch
        {
            "auto" => "",
            "dev" => " dev",
            "release" => " release",
            _ => throw new ArgumentException("Mode must be auto, dev or release."),
        };
        var wait = resumeSessionId is null ? "$null = [Console]::ReadLine(); " : "";
        var resumeArg = resumeSessionId is null ? "" : $" --resume {Literal(resumeSessionId)}";
        var command = $"{wait}& {Literal(pwsh)} -NoProfile -File {Literal(shim)}{modeArg} -WorktreePath {Literal(cwd)}{resumeArg}";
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
