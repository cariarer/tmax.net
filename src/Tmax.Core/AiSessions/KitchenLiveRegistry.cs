using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Tmax.Core.AiSessions;

/// <summary>
/// Reads Gizmo's Kitchen's live-session registry: one JSON file per running kitchen in
/// <c>~/GizmosKitchen/live-sessions</c> (schemaVersion 1). Dead, unknown or malformed entries are skipped.
/// </summary>
public static class KitchenLiveRegistry
{
    public static string DefaultRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "GizmosKitchen", "live-sessions");

    public static List<SessionSummary> Read(string root, Func<int, DateTimeOffset?>? processStart = null)
    {
        processStart ??= ProcessStart;
        var sessions = new List<SessionSummary>();
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(root, "*.json").ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return sessions; }
        foreach (var file in files)
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllBytes(file));
                var session = Parse(json.RootElement, Path.GetFileNameWithoutExtension(file), processStart, root);
                if (session is not null) sessions.Add(session);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return sessions;
    }

    public static bool? IsEnded(string root, string id)
    {
        if (!ValidId(id)) return null;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, id + ".json")));
            var entry = json.RootElement;
            if (entry.ValueKind != JsonValueKind.Object || Text(entry, "sessionId") != id ||
                Number(entry, "schemaVersion") != 1 || Text(entry, "provider") != "gizmos-kitchen" ||
                Number(entry, "launcherProcessId") is not > 0 || Time(entry, "launcherProcessStart") is null)
                return null;
            if (!Alive(entry, "launcherProcessId", "launcherProcessStart", ProcessStart)) return true;
            if (entry.TryGetProperty("cliProcessId", out var cli) && cli.ValueKind != JsonValueKind.Null)
            {
                if (Number(entry, "cliProcessId") is not > 0 || Time(entry, "cliProcessStart") is null) return null;
                if (!Alive(entry, "cliProcessId", "cliProcessStart", ProcessStart)) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static SessionSummary? Parse(JsonElement entry, string fileId, Func<int, DateTimeOffset?> processStart, string root)
    {
        if (entry.ValueKind != JsonValueKind.Object || Number(entry, "schemaVersion") != 1 ||
            Text(entry, "provider") != "gizmos-kitchen") return null;
        var id = Text(entry, "sessionId");
        var cwd = Text(entry, "cwd");
        var name = Text(entry, "name");
        var status = Text(entry, "status") switch
        {
            "starting" or "idle" => SessionStatus.Idle,
            "thinking" => SessionStatus.Thinking,
            "executingTool" => SessionStatus.ExecutingTool,
            "waitingForUser" => SessionStatus.WaitingForUser,
            _ => null,
        };
        if (status is null || id != fileId || !ValidId(id) || cwd is null || !ValidText(cwd, 4096) ||
            !Path.IsPathFullyQualified(cwd) || !ValidText(name, 256)) return null;
        if (!Alive(entry, "launcherProcessId", "launcherProcessStart", processStart)) return null;
        if (entry.TryGetProperty("cliProcessId", out var cli) && cli.ValueKind != JsonValueKind.Null &&
            !Alive(entry, "cliProcessId", "cliProcessStart", processStart)) return null;

        var updated = Time(entry, "updatedAt");
        var started = Time(entry, "startedAt");
        if (updated is null || started is null) return null;
        return new SessionSummary
        {
            Id = id!,
            Provider = "copilot",
            Kitchen = true,
            KitchenLive = true,
            KitchenPaneId = ValidId(Text(entry, "tmaxPaneId")) ? Text(entry, "tmaxPaneId") : null,
            KitchenMode = Text(entry, "launchMode") is "dev" or "release" ? Text(entry, "launchMode") : null,
            KitchenWorktreePath = Text(entry, "worktreePath") is { } worktree &&
                ValidText(worktree, 4096) && Path.IsPathFullyQualified(worktree) ? worktree :
                Text(entry, "worktreePath") is null && Text(entry, "launchMode") == "release" ? cwd : null,
            Cwd = cwd!,
            Summary = name!,
            Goal = ReadGoal(root, id!, Number(entry, "launcherProcessId")!.Value, Time(entry, "launcherProcessStart")!.Value),
            Status = status,
            LastActivityTime = updated.Value.ToUnixTimeMilliseconds(),
            CreatedAt = started.Value.ToUnixTimeMilliseconds(),
        };
    }

    private static string? ReadGoal(string root, string id, int launcherPid, DateTimeOffset launcherStart)
    {
        if (!Guid.TryParse(id, out var sessionId)) return null;
        var homes = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root))!, "homes");
        try
        {
            var matches = new List<string>();
            foreach (var home in Directory.EnumerateDirectories(homes))
            {
                var runs = Path.Combine(home, ".kitchen", "runs");
                if (!Directory.Exists(runs) || !Directory.EnumerateFiles(runs, "*.json").Any(file =>
                    IsLauncherRun(file, launcherPid, launcherStart))) continue;
                var state = Path.Combine(home, "harness", "state");
                var filename = sessionId.ToString("D") + ".json";
                var task = ReadState(Path.Combine(state, "session-task", filename), false);
                var goal = task ?? ReadState(Path.Combine(state, "delivery-context", filename), true);
                if (goal is not null) matches.Add(goal);
            }

            return matches.Count == 1 ? matches[0] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsLauncherRun(string path, int pid, DateTimeOffset start)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            var run = json.RootElement;
            return run.ValueKind == JsonValueKind.Object && Number(run, "processId") == pid &&
                   long.TryParse(Text(run, "processStart"), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
                   Math.Abs(ticks - start.UtcTicks) < TimeSpan.TicksPerSecond;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static string? ReadState(string path, bool delivery)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            var entry = json.RootElement;
            if (entry.ValueKind != JsonValueKind.Object) return null;
            if (delivery && (!ValidText(Text(entry, "orderId"), 256) ||
                             !ValidText(Text(entry, "controllerId"), 256))) return null;
            var value = Text(entry, delivery ? "goal" : "title");
            if (!ValidText(value, delivery ? 4096 : 120)) return null;
            if (!delivery && Number(entry, "additionalTasks") is int count && count is >= 0 and <= 100000)
                return count switch
                {
                    1 => $"{value} und 1 weitere Aufgabe",
                    > 1 => $"{value} und {count} weitere Aufgaben",
                    _ => value,
                };
            return delivery ? value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // A reused PID has a different start time, so both must match (kitchen contract: under one second).
    private static bool Alive(JsonElement entry, string pidName, string startName, Func<int, DateTimeOffset?> processStart)
    {
        var pid = Number(entry, pidName);
        var expected = Time(entry, startName);
        if (pid is not > 0 || expected is null) return false;
        var actual = processStart(pid.Value);
        return actual is not null && Math.Abs((actual.Value - expected.Value).TotalSeconds) < 1;
    }

    private static DateTimeOffset? ProcessStart(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return new DateTimeOffset(process.StartTime.ToUniversalTime());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static bool ValidId(string? id) =>
        id is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(id[0]) && !id.Contains("..") &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool ValidText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl);

    private static string? Text(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : null;

    private static DateTimeOffset? Time(JsonElement entry, string name) =>
        DateTimeOffset.TryParse(Text(entry, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time : null;
}
