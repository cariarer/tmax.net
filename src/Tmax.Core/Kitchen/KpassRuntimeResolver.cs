using System.Text.Json.Nodes;
using Tmax.Core.Config;

namespace Tmax.Core.Kitchen;

/// <summary>Outcome of locating a <c>kpass</c> executable: either a path or a human-readable reason.</summary>
public sealed record KpassRuntimeResolution
{
    public string? ExecutablePath { get; private init; }

    public string? Error { get; private init; }

    public static KpassRuntimeResolution Found(string path) => new() { ExecutablePath = path };

    public static KpassRuntimeResolution Missing(string reason) => new() { Error = reason };
}

/// <summary>Which Küchenpass runtime the user picked: <c>release</c> (default), <c>dev-current</c> or <c>custom</c> with a path.</summary>
public sealed record KpassRuntimeSetting(string? Mode, string? CustomPath = null)
{
    public const string Release = "release";
    public const string DevCurrent = "dev-current";
    public const string Custom = "custom";

    /// <summary>Unknown or empty modes fall back to the release home, the default.</summary>
    public string NormalizedMode => Mode?.Trim().ToLowerInvariant() switch
    {
        DevCurrent or "dev" => DevCurrent,
        Custom => Custom,
        _ => Release,
    };

    public bool IsCustom => NormalizedMode == Custom;

    /// <summary>The custom path with environment variables and a leading <c>~</c> expanded; empty when none is configured.</summary>
    public string ExpandedCustomPath(DirectoryInfo userProfile)
    {
        var expanded = Environment.ExpandEnvironmentVariables(CustomPath?.Trim() ?? "");
        var homeRelative = expanded is "~" || expanded.StartsWith("~/") || expanded.StartsWith("~\\");
        return homeRelative ? Path.Combine(userProfile.FullName, expanded[1..].TrimStart('/', '\\')) : expanded;
    }
}

/// <summary>
/// Locates the Küchenpass CLI. A kitchen home lives in <c>~/GizmosKitchen/homes/&lt;release|dev-current&gt;</c> and keeps
/// <c>kuechenpass/config.json</c> (with the active <c>runtimePath</c>) next to <c>kuechenpass/runtime/&lt;version&gt;/</c>.
/// The configured runtime wins; without a usable config the newest installed runtime is used.
/// </summary>
public static class KpassRuntimeResolver
{
    private const string KitchenDirName = "kuechenpass";

    public static string ExecutableName => OperatingSystem.IsWindows() ? "kpass.exe" : "kpass";

    /// <param name="setting">The user's runtime choice.</param>
    /// <param name="userProfile">Home folder the kitchen homes hang off; the current user's by default.</param>
    public static KpassRuntimeResolution Resolve(KpassRuntimeSetting setting, DirectoryInfo? userProfile = null)
    {
        userProfile ??= new DirectoryInfo(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (setting.IsCustom) return ResolveCustom(setting, userProfile);

        var home = new DirectoryInfo(Path.Combine(userProfile.FullName, "GizmosKitchen", "homes", setting.NormalizedMode));
        return ResolveKitchenDir(new DirectoryInfo(Path.Combine(home.FullName, KitchenDirName)))
            ?? KpassRuntimeResolution.Missing($"No kpass runtime found in the {setting.NormalizedMode} kitchen home ({home.FullName}).");
    }

    private static KpassRuntimeResolution ResolveCustom(KpassRuntimeSetting setting, DirectoryInfo userProfile)
    {
        var path = setting.ExpandedCustomPath(userProfile);
        if (path.Length == 0) return KpassRuntimeResolution.Missing("No custom kpass path configured.");
        if (File.Exists(path)) return KpassRuntimeResolution.Found(path);

        var dir = new DirectoryInfo(path);
        if (!dir.Exists) return KpassRuntimeResolution.Missing($"Custom kpass path does not exist: {path}");

        return DirectExecutable(dir) is { } direct ? KpassRuntimeResolution.Found(direct.FullName)
            : ResolveKitchenDir(new DirectoryInfo(Path.Combine(path, KitchenDirName))) is { } fromHome ? fromHome
            : ResolveKitchenDir(dir)
            ?? KpassRuntimeResolution.Missing($"No kpass executable found in {path}.");
    }

    /// <summary>Resolves from a <c>kuechenpass</c> directory; null when neither config nor runtimes yield an executable.</summary>
    private static KpassRuntimeResolution? ResolveKitchenDir(DirectoryInfo kitchenDir)
    {
        if (!kitchenDir.Exists) return null;
        var executable = ConfiguredRuntime(kitchenDir) ?? NewestRuntime(new DirectoryInfo(Path.Combine(kitchenDir.FullName, "runtime")));
        return executable is null ? null : KpassRuntimeResolution.Found(executable.FullName);
    }

    private static FileInfo? ConfiguredRuntime(DirectoryInfo kitchenDir)
    {
        var config = JsonFile.TryRead(Path.Combine(kitchenDir.FullName, "config.json"));
        var runtimePath = config?["runtimePath"] is JsonValue node && node.TryGetValue<string>(out var text) ? text : null;
        if (string.IsNullOrWhiteSpace(runtimePath)) return null;

        var expanded = Environment.ExpandEnvironmentVariables(runtimePath.Trim());
        var full = Path.IsPathRooted(expanded) ? expanded : Path.Combine(kitchenDir.FullName, expanded);
        if (File.Exists(full)) return new FileInfo(full);

        var runtimeDir = new DirectoryInfo(full);
        return DirectExecutable(runtimeDir) ?? FindExecutable(runtimeDir);
    }

    private static FileInfo? NewestRuntime(DirectoryInfo runtimeDir)
    {
        if (!runtimeDir.Exists) return null;
        try
        {
            return runtimeDir.EnumerateDirectories()
                .OrderByDescending(d => d.RuntimeVersion())
                .ThenByDescending(d => d.LastWriteTimeUtc)
                .ThenByDescending(d => d.Name, StringComparer.Ordinal)
                .Select(d => DirectExecutable(d) ?? FindExecutable(d))
                .FirstOrDefault(exe => exe is not null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Numeric part of a runtime folder like <c>0.1.0-6eecc4ba3b59</c>; unparsable names sort first.</summary>
    private static Version RuntimeVersion(this DirectoryInfo runtimeFolder)
    {
        var numeric = runtimeFolder.Name.Split('-', '+')[0];
        return Version.TryParse(numeric, out var version) ? version : new Version(0, 0);
    }

    private static FileInfo? DirectExecutable(DirectoryInfo dir)
    {
        var candidate = new FileInfo(Path.Combine(dir.FullName, ExecutableName));
        return candidate.Exists ? candidate : null;
    }

    /// <summary>Runtimes may nest the executable (<c>&lt;version&gt;\…\kpass.exe</c>); search a few levels deep.</summary>
    private static FileInfo? FindExecutable(DirectoryInfo dir)
    {
        if (!dir.Exists) return null;
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true };
            return dir.EnumerateFiles(ExecutableName, options).OrderBy(f => f.FullName.Length).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
