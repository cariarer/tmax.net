using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Porta.Pty;
using Tmax.Core.Platform;

namespace Tmax.Core.Pty;

/// <summary>
/// Owns all PTY sessions (port of src/main/pty-manager.ts plus the PTY_CREATE checks from main.ts).
/// Transport-agnostic: the WebSocket bridge to the UI and (later) the MCP server both use this class.
/// </summary>
public sealed partial class PtyManager : IAsyncDisposable
{
    // Vars that break child processes or could hijack spawned shells (original ELECTRON_ENV_BLOCKLIST).
    private static readonly HashSet<string> EnvBlocklist = new(StringComparer.OrdinalIgnoreCase)
    {
        "ELECTRON_RUN_AS_NODE", "ELECTRON_NO_ASAR", "ELECTRON_NO_ATTACH_CONSOLE", "ELECTRON_ENABLE_LOGGING",
        "ELECTRON_ENABLE_STACK_DUMPING", "ELECTRON_DEFAULT_ERROR_MODE", "ELECTRON_OVERRIDE_DIST_PATH",
        "GOOGLE_API_KEY", "GOOGLE_DEFAULT_CLIENT_ID", "GOOGLE_DEFAULT_CLIENT_SECRET", "ORIGINAL_XDG_CURRENT_DESKTOP",
        "NODE_OPTIONS", "LD_PRELOAD", "LD_LIBRARY_PATH", "DYLD_INSERT_LIBRARIES", "DYLD_LIBRARY_PATH",
        "DYLD_FRAMEWORK_PATH", "NODE_EXTRA_CA_CERTS",
        // Our own host process settings must not leak into user shells.
        "DOTNET_STARTUP_HOOKS", "ASPNETCORE_URLS", "ASPNETCORE_ENVIRONMENT",
        // Set per pane below; never inherited from tmax's own environment.
        PaneTitleFiles.EnvVar, "TMAX_PANE_ID", "TMAX_MCP_CONFIG",
    };

    // Reports the cwd via OSC 7 after every prompt (used by explorer, diff, "new pane here").
    // OSC 9;9 repeats the raw path, so a literal "%20" in a directory name stays unambiguous.
    private const string PowerShellIntegration =
        "$Global:__tmax_origPrompt = $function:prompt\n" +
        "function Global:prompt {\n" +
        "  $p = & $Global:__tmax_origPrompt\n" +
        "  $d = $executionContext.SessionState.Path.CurrentLocation.ProviderPath\n" +
        "  if ($executionContext.SessionState.Path.CurrentLocation.Provider.Name -eq 'FileSystem') {\n" +
        "    $u = [Uri]::new($d).AbsoluteUri\n" +
        "    $esc = [char]27\n" +
        "    $bel = [char]7\n" +
        "    [Console]::Write(\"${esc}]7;${u}${bel}${esc}]9;9;${d}${bel}${esc}]133;A${bel}\")\n" +
        "  }\n" +
        "  return $p\n" +
        "}\n";

    // zsh has no PROMPT_COMMAND: add a precmd hook. It also fires chpwd once on the first prompt so
    // prompt themes that fill their cwd segment from chpwd show it although no `cd` happened.
    private const string ZshIntegration =
        "__tmax_precmd() { if [[ -z \"$_TMAX_CHPWD_FIRED\" ]]; then _TMAX_CHPWD_FIRED=1; " +
        "(( ${+functions[chpwd]} )) && chpwd; [[ -n \"${chpwd_functions+x}\" ]] && for _f in \"${chpwd_functions[@]}\"; do " +
        "(( ${+functions[$_f]} )) && \"$_f\"; done; fi; printf '\\e]7;file://%s\\a\\e]9;9;%s\\a\\e]133;A\\a' \"$PWD\" \"$PWD\"; }; precmd_functions+=(__tmax_precmd)";

    private static readonly Lazy<string?> PowerShellScript = new(() =>
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "tmax-pwsh-integration.ps1");
            File.WriteAllText(path, PowerShellIntegration);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    });

    private readonly ConcurrentDictionary<string, PtySession> _sessions = new();
    private readonly Func<IReadOnlyList<ShellProfile>> _profiles;
    private readonly PaneTitleFiles? _titleFiles;
    private readonly string? _mcpConfigPath;

    /// <param name="profiles">Allowed shells. Read on every spawn, so config edits apply immediately.</param>
    /// <param name="titleFiles">Optional TMAX_TITLE_FILE support.</param>
    public PtyManager(Func<IReadOnlyList<ShellProfile>> profiles, PaneTitleFiles? titleFiles = null, string? mcpConfigPath = null)
    {
        _profiles = profiles;
        _titleFiles = titleFiles;
        _mcpConfigPath = mcpConfigPath;
    }

    public PtyManager(IReadOnlyList<ShellProfile>? profiles = null)
    {
        var fixedProfiles = profiles ?? ShellProfiles.Detect();
        _profiles = () => fixedProfiles;
    }

    /// <summary>Raised on a background thread for every output chunk.</summary>
    public event Action<string, string>? DataReceived;

    /// <summary>Raised once per session when its process exits.</summary>
    public event Action<string, int?>? Exited;

    /// <summary>True when the first WSL pane opens, false when the last one closes (TASK-158).</summary>
    public event Action<bool>? WslActiveChanged;

    private readonly ConcurrentDictionary<string, byte> _wslPanes = new();

    private void TrackWsl(string id, bool add)
    {
        if (add ? _wslPanes.TryAdd(id, 0) && _wslPanes.Count == 1 : _wslPanes.TryRemove(id, out _) && _wslPanes.IsEmpty)
            WslActiveChanged?.Invoke(add);
    }

    public IReadOnlyList<ShellProfile> Profiles => _profiles();

    public IReadOnlyCollection<PtySession> Sessions => _sessions.Values.ToArray();

    public PtySession? Get(string id) => _sessions.GetValueOrDefault(id);

    public Task<PtyInfo> CreateAsync(PtyCreateOptions opts, CancellationToken ct = default) =>
        CreateAsync(opts, null, ct);

    /// <summary>Starts a backend-selected profile; never pass a profile supplied by a transport client.</summary>
    public Task<PtyInfo> CreateTrustedAsync(PtyCreateOptions opts, ShellProfile profile, CancellationToken ct = default) =>
        CreateAsync(opts, profile, ct);

    private async Task<PtyInfo> CreateAsync(PtyCreateOptions opts, ShellProfile? trustedProfile, CancellationToken ct)
    {
        if (!IdPattern().IsMatch(opts.Id))
            throw new ArgumentException($"Invalid pane id: {opts.Id}");
        if (_sessions.ContainsKey(opts.Id))
            throw new InvalidOperationException($"Pane id already in use: {opts.Id}");
        if (opts.RequireCwd && (!string.IsNullOrEmpty(opts.WslDistro) ||
            string.IsNullOrWhiteSpace(opts.Cwd) || !Path.IsPathFullyQualified(opts.Cwd) || !Directory.Exists(opts.Cwd)))
            throw new ArgumentException("An existing absolute native working directory is required.");

        var profile = trustedProfile ?? ResolveProfile(opts.ShellPath);
        var cols = Math.Clamp(opts.Cols, 1, 500);
        var rows = Math.Clamp(opts.Rows, 1, 200);
        var shellName = Path.GetFileName(profile.Path).ToLowerInvariant();
        var isWsl = !string.IsNullOrEmpty(opts.WslDistro) || shellName is "wsl.exe" or "wsl";

        // Arguments come from the trusted profile, never from the frontend. For a WSL distro
        // the distro and its Linux cwd are passed to wsl.exe instead.
        List<string> args;
        string cwd;
        if (!string.IsNullOrEmpty(opts.WslDistro))
        {
            if (!PathGuard.IsValidWslDistro(opts.WslDistro)) throw new ArgumentException($"Invalid WSL distro name: {opts.WslDistro}");
            args = ["-d", opts.WslDistro];
            if (opts.Cwd?.StartsWith('/') == true) args.AddRange(["--cd", opts.Cwd]);
            cwd = HomeDir; // the Windows side still needs a valid directory
        }
        else
        {
            args = [.. profile.Args];
            cwd = opts.RequireCwd ? opts.Cwd! : ResolveCwd(opts.Cwd ?? profile.Cwd);
        }

        var env = new Dictionary<string, string>
        {
            ["TERM"] = "xterm-256color",
            // Like the original: AI CLIs that detect VS Code use their non-Ink renderer, which keeps
            // the conversation in the scrollback instead of redrawing it in place.
            ["TERM_PROGRAM"] = "vscode",
            ["TMAX_VERSION"] = "1",
            ["COLORTERM"] = "truecolor",
            // Lets programs inside the pane (e.g. an agent using the future MCP server) identify their pane.
            ["TMAX_PANE_ID"] = opts.Id,
        };
        foreach (var key in EnvBlocklist) env.TryAdd(key, ""); // empty value = remove (Porta.Pty semantics)
        foreach (var extra in new[] { profile.Env, opts.Env })
        {
            if (extra is null) continue;
            foreach (var (key, value) in extra)
                if (!EnvBlocklist.Contains(key)) env[key] = value;
        }
        if (_mcpConfigPath is not null) env["TMAX_MCP_CONFIG"] = _mcpConfigPath;

        var titleFile = _titleFiles?.Register(opts.Id);
        if (titleFile is not null) env[PaneTitleFiles.EnvVar] = titleFile;
        if (OperatingSystem.IsWindows() && isWsl)
        {
            var translated = new List<string>();
            if (titleFile is not null) translated.Add(PaneTitleFiles.EnvVar);
            if (_mcpConfigPath is not null) translated.Add("TMAX_MCP_CONFIG");
            if (translated.Count > 0)
            {
                var existing = env.GetValueOrDefault("WSLENV") ?? Environment.GetEnvironmentVariable("WSLENV") ?? "";
                var entries = existing.Split(':', StringSplitOptions.RemoveEmptyEntries)
                    .Where(e => !translated.Contains(e.Split('/')[0], StringComparer.OrdinalIgnoreCase));
                env["WSLENV"] = string.Join(':', entries.Concat(translated.Select(name => $"{name}/up")));
            }
        }

        if (!isWsl && shellName.StartsWith("bash"))
            env["PROMPT_COMMAND"] = "printf \"\\e]7;file://%s\\a\\e]9;9;%s\\a\\e]133;A\\a\" \"$(pwd)\" \"$(pwd)\"";

        var isPowerShell = shellName.StartsWith("pwsh") || shellName.StartsWith("powershell");
        var hasCustomCommand = args.Any(a => CustomCommandArg().IsMatch(a));
        if (isPowerShell && !hasCustomCommand && PowerShellScript.Value is { } script)
            args.AddRange(["-NoExit", "-Command", $". '{script.Replace("'", "''")}'"]);

        IPtyConnection connection;
        try
        {
            connection = await PtyProvider.SpawnAsync(new PtyOptions
            {
                Name = opts.Id,
                App = profile.Path,
                CommandLine = args.ToArray(),
                Cwd = cwd,
                Cols = cols,
                Rows = rows,
                Environment = env,
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            _titleFiles?.Release(opts.Id);
            throw;
        }
        // Unix PTYs do not fail when the child's chdir fails; the shell would silently start elsewhere.
        if (opts.RequireCwd && !Directory.Exists(cwd))
        {
            try { connection.Kill(); } catch (InvalidOperationException) { /* already gone */ }
            connection.Dispose();
            _titleFiles?.Release(opts.Id);
            throw new InvalidOperationException("The required working directory disappeared while the terminal started.");
        }

        var info = new PtyInfo(opts.Id, connection.Pid, profile.Path, cwd, cols, rows);
        var session = new PtySession(info, connection,
            onData: (s, data) => DataReceived?.Invoke(s.Id, data),
            onExit: (s, code) =>
            {
                _sessions.TryRemove(s.Id, out _);
                TrackWsl(s.Id, add: false);
                _titleFiles?.Release(s.Id);
                Exited?.Invoke(s.Id, code);
            });

        if (!_sessions.TryAdd(opts.Id, session))
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"Pane id already in use: {opts.Id}");
        }

        if (isWsl) TrackWsl(opts.Id, add: true);
        if (!isWsl && shellName.StartsWith("zsh"))
            _ = InjectZshIntegrationAsync(session);

        return info;
    }

    private static async Task InjectZshIntegrationAsync(PtySession session)
    {
        await Task.Delay(200).ConfigureAwait(false);
        await session.WriteAsync(ZshIntegration + "\r").ConfigureAwait(false);
        await Task.Delay(200).ConfigureAwait(false);
        await session.WriteAsync("clear\r").ConfigureAwait(false);
    }

    public Task WriteAsync(string id, string data, CancellationToken ct = default) =>
        Get(id)?.WriteAsync(data, ct) ?? Task.CompletedTask;

    public void Resize(string id, int cols, int rows) =>
        Get(id)?.Resize(Math.Clamp(cols, 1, 500), Math.Clamp(rows, 1, 200));

    public void Kill(string id)
    {
        Get(id)?.Kill();
        _titleFiles?.Release(id);
    }

    public PtyStats? GetStats(string id) => Get(id)?.Stats;

    public string GetExternalTitle(string id) => _titleFiles?.GetTitle(id) ?? "";

    public void DisableExternalTitle(string id) => _titleFiles?.Disable(id);

    public async Task<List<string>> GetChildProcessNamesAsync(string id) =>
        Get(id) is { } s ? await ProcessTree.GetDescendantNamesAsync(s.Info.Pid).ConfigureAwait(false) : [];

    private ShellProfile ResolveProfile(string? shellPath)
    {
        var profiles = _profiles();
        if (string.IsNullOrEmpty(shellPath))
            return profiles.FirstOrDefault() ?? throw new InvalidOperationException("No shell found on this system.");

        return profiles.FirstOrDefault(p => PathsEqual(p.Path, shellPath))
               ?? throw new UnauthorizedAccessException($"Shell path not in configured profiles: {shellPath}");
    }

    private static string HomeDir => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Existing directory; "~" / "~/x" expanded; anything else falls back to the home directory.</summary>
    public static string ResolveCwd(string? cwd)
    {
        if (!string.IsNullOrEmpty(cwd) && (cwd == "~" || cwd.StartsWith("~/") || cwd.StartsWith("~\\")))
            cwd = Path.Join(HomeDir, cwd[1..]);
        if (!string.IsNullOrEmpty(cwd) && Directory.Exists(cwd)) return cwd;
        return HomeDir;
    }

    private static bool PathsEqual(string a, string b)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // Bare names like "cmd.exe" / "wsl.exe" in the config are compared as written.
        if (!Path.IsPathRooted(a) || !Path.IsPathRooted(b)) return string.Equals(a, b, cmp);
        return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), cmp);
    }

    [GeneratedRegex(@"^[A-Za-z0-9_\-:.]{1,128}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^-(Command|c|File|f|EncodedCommand)$", RegexOptions.IgnoreCase)]
    private static partial Regex CustomCommandArg();

    public async ValueTask DisposeAsync()
    {
        foreach (var session in _sessions.Values)
            await session.DisposeAsync().ConfigureAwait(false);
        _sessions.Clear();
        _titleFiles?.Dispose();
    }
}
