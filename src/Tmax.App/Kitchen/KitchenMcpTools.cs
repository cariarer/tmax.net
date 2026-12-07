using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Tmax.Core.AiSessions;
using Tmax.Core.Config;
using Tmax.Core.Git;
using Tmax.Core.Platform;

namespace Tmax.App.Kitchen;

[McpServerToolType]
public sealed class KitchenMcpTools
{
    [McpServerTool(Name = "open_terminal")]
    [Description("Open one terminal and verify its shell-reported working directory at a prompt. The shell must emit OSC 7 or OSC 9;9 and OSC 133;A.")]
    public static async Task<string> OpenTerminal(
        KitchenTerminalRequests requests,
        [Description("Existing absolute native working directory.")] string cwd,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return $"Terminal {await requests.OpenAsync(cwd, null, cancellationToken)} opened.";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "kitchen_start")]
    [Description("Open a terminal in a Git worktree root and start a kitchen there. Only on explicit request; startup is not verified, the session appears in AI Sessions once the kitchen registers it.")]
    public static async Task<object> KitchenStart(
        KitchenTerminalRequests requests,
        [Description("Existing absolute native path of a Git worktree root.")] string worktreePath,
        [Description("auto (kitchen picks dev in the Gizmo repository, else release), dev or release.")] string mode = "auto",
        CancellationToken cancellationToken = default)
    {
        if (mode is not ("auto" or "dev" or "release"))
            throw new McpException("Mode must be auto, dev or release.");
        try
        {
            if (string.IsNullOrWhiteSpace(worktreePath) || !Path.IsPathFullyQualified(worktreePath) ||
                !Directory.Exists(worktreePath))
                throw new ArgumentException("worktreePath must be the existing absolute root of a Git worktree.");

            string gitRoot;
            try
            {
                gitRoot = await GitDiffService.GetGitRootAsync(worktreePath);
            }
            catch (Exception ex) when (ex is ProcessFailedException or Win32Exception or DirectoryNotFoundException or TimeoutException)
            {
                throw new McpException("worktreePath must be the root of an existing Git worktree.");
            }

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            // git reports the physical root, so a symlinked worktree path is compared after resolving links.
            if (!string.Equals(Normalize(gitRoot), Normalize(worktreePath), comparison) &&
                !(Directory.Exists(gitRoot) && string.Equals(
                    Normalize(PathGuard.ResolveDirectory(gitRoot)), Normalize(PathGuard.ResolveDirectory(worktreePath)), comparison)))
                throw new McpException("worktreePath must be the root of an existing Git worktree.");

            return new { terminalId = await requests.OpenAsync(worktreePath, mode, cancellationToken) };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new McpException(ex.Message);
        }
    }
}

/// <summary>Polls the kitchen live-session registry; polling also notices kitchens that died without cleanup.</summary>
public sealed class KitchenLiveSessionWatcher(KitchenSessionCatalog catalog, ILogger<KitchenLiveSessionWatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // TMAX_KITCHEN_LIVE_DIR isolates tests from the real registry, like TMAX_DATA_DIR.
        var root = Environment.GetEnvironmentVariable("TMAX_KITCHEN_LIVE_DIR") is { Length: > 0 } dir ? dir : KitchenLiveRegistry.DefaultRoot;
        var kitchenRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root))!;
        using var history = new KitchenSessionHistory(kitchenRoot, Path.Combine(AppPaths.DataDir, "kitchen-completed"),
            (path, error) => logger.LogWarning(error, "Kitchen history could not be read or written: {Path}", path));
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            var live = history.ReconcileLive(root, KitchenLiveRegistry.Read(root));
            catalog.SetKitchenSessions(live, history.Read(live));
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}