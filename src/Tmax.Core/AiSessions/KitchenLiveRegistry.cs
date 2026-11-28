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
                var session = Parse(json.RootElement, Path.GetFileNameWithoutExtension(file), processStart);
                if (session is not null) sessions.Add(session);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return sessions;
    }

    private static SessionSummary? Parse(JsonElement entry, string fileId, Func<int, DateTimeOffset?> processStart)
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
            Cwd = cwd!,
            Summary = name!,
            Status = status,
            LastActivityTime = updated.Value.ToUnixTimeMilliseconds(),
            CreatedAt = started.Value.ToUnixTimeMilliseconds(),
        };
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
