using System.ComponentModel;
using Tmax.Core.Platform;

namespace Tmax.Core.Git;

internal static class Git
{
    public static Task<string> RunAsync(string cwd, params string[] args) =>
        ProcessRunner.RunAsync(FindGit(cwd), args, cwd, TimeSpan.FromSeconds(60));

    private static string FindGit(string cwd)
    {
        var executable = OperatingSystem.IsWindows() ? "git.exe" : "git";
        var worktree = PathGuard.ResolveDirectory(cwd);
        var launchDirectory = PathGuard.ResolveDirectory(Environment.CurrentDirectory);
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var directory = entry.Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.Combine(directory, executable);
            if (!File.Exists(candidate)) continue;
            var resolvedDirectory = PathGuard.ResolveDirectory(directory);
            var resolvedFile = new FileInfo(Path.Combine(resolvedDirectory, executable)).ResolveLinkTarget(true);
            candidate = resolvedFile?.FullName ?? Path.Combine(resolvedDirectory, executable);
            var targetDirectory = PathGuard.ResolveDirectory(Path.GetDirectoryName(candidate)!);
            if (PathGuard.MayBeWithin(worktree, resolvedDirectory) || PathGuard.MayBeWithin(worktree, targetDirectory) ||
                ((PathGuard.MayBeWithin(launchDirectory, resolvedDirectory) || PathGuard.MayBeWithin(launchDirectory, targetDirectory)) &&
                 !IsSystemGit(launchDirectory, resolvedDirectory, targetDirectory)))
                continue;
            if (!OperatingSystem.IsWindows() &&
                (File.GetUnixFileMode(candidate) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                continue;
            return candidate;
        }
        throw new Win32Exception("Git was not found on a trusted absolute PATH entry.");
    }

    private static bool IsSystemGit(string launchDirectory, string directory, string targetDirectory)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.Equals(launchDirectory, Path.GetPathRoot(launchDirectory), comparison) &&
            (!Path.IsPathFullyQualified(home) || !string.Equals(launchDirectory, PathGuard.ResolveDirectory(home), comparison)))
            return false;

        var roots = OperatingSystem.IsWindows()
            ? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git") }
            : new[] { "/usr/bin", "/bin", "/usr/local", "/opt/homebrew" };
        return roots.Any(root => Path.IsPathFullyQualified(root) &&
            PathGuard.IsWithin(root, directory) && PathGuard.IsWithin(root, targetDirectory));
    }

    /// <summary>git prints forward slashes; use the native separator like the original.</summary>
    public static string NativePath(string p) => p.Trim().Replace('/', Path.DirectorySeparatorChar);

    /// <summary>Refs coming from the UI must not be parsed as options (e.g. "--upload-pack=…").</summary>
    public static void AssertRef(string? value, string what)
    {
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith('-') || value.Any(char.IsControl))
            throw new ArgumentException($"Invalid {what}: {value}");
    }
}
