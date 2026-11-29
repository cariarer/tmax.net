namespace Tmax.Core.Platform;

/// <summary>Port of src/main/utils/security-guards.ts.</summary>
public static class PathGuard
{
    private static StringComparison Cmp => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>True when <paramref name="path"/> is the root itself or below it (no sibling-prefix match).</summary>
    public static bool IsWithin(string root, string path) => IsWithin(root, path, Cmp);

    /// <summary>
    /// Conservative containment for excluding candidates (e.g. executables on PATH): also case-insensitive on
    /// macOS, whose default volumes ignore case. Never use it to allow access.
    /// </summary>
    public static bool MayBeWithin(string root, string path) =>
        IsWithin(root, path, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsWithin(string root, string path, StringComparison comparison)
    {
        var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var prefix = Path.EndsInDirectorySeparator(r) ? r : r + Path.DirectorySeparatorChar;
        return string.Equals(r, p, comparison) || p.StartsWith(prefix, comparison);
    }

    /// <summary>Resolves symbolic links in an existing directory path.</summary>
    public static string ResolveDirectory(string path) => ResolveDirectory(path, 0);

    private static string ResolveDirectory(string path, int depth)
    {
        if (depth > 40) throw new IOException("Too many levels of symbolic links.");
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            // A link target may itself lie below a link (macOS: /var -> /private/var), so resolve it again.
            if (new DirectoryInfo(current).ResolveLinkTarget(true) is { } target)
                current = ResolveDirectory(target.FullName, depth + 1);
        }
        return current;
    }

    /// <summary>Resolves <paramref name="relative"/> against <paramref name="root"/>; throws if it escapes.</summary>
    public static string ResolveWithin(string root, string relative)
    {
        var resolved = Path.GetFullPath(relative, Path.GetFullPath(root));
        if (!IsWithin(root, resolved)) throw new UnauthorizedAccessException("Path traversal detected");
        return resolved;
    }

    public static bool IsValidWslDistro(string? distro) =>
        !string.IsNullOrEmpty(distro) && (char.IsLetterOrDigit(distro[0]) || distro[0] == '_')
        && distro.All(c => char.IsLetterOrDigit(c) || c is '_' or '.' or '-');

    /// <summary>A bare file name: no separators, not "." / "..".</summary>
    public static bool IsPlainName(string? name) =>
        !string.IsNullOrEmpty(name) && name.IndexOfAny(['/', '\\']) < 0 && name is not ("." or "..");
}
