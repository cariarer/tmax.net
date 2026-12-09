using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tmax.Core.Kitchen;

public static class KpassBoardStatus
{
    public const string Ok = "ok";
    public const string Unavailable = "unavailable";
    public const string Incompatible = "incompatible";
}

public sealed record KpassStep(int? Index, string? Title, string? Status, string? Note);

public sealed record KpassProgress(int Completed, int Total);

public sealed record KpassRuntimeInfo(string? Version, string? Home, string? Environment);

public sealed record KpassOrder
{
    public required string Id { get; init; }
    public string? Goal { get; init; }
    public string? Title { get; init; }
    public string? Status { get; init; }
    /// <summary>dev | release | unknown, as reported by kpass.</summary>
    public string? Environment { get; init; }
    public string? OwnerActorId { get; init; }
    public string? ControllerId { get; init; }
    public List<string> CopilotSessionIds { get; init; } = [];
    public List<string> WorktreePaths { get; init; } = [];
    public string? WorkItemId { get; init; }
    public List<KpassStep> Steps { get; init; } = [];
    public KpassStep? ActiveStep { get; init; }
    public KpassProgress? Progress { get; init; }
    public string? CreatedAt { get; init; }
    public string? UpdatedAt { get; init; }
}

public sealed record KpassActorSession(string? ActorId, string? CopilotSessionId, int? Pid, string? Cwd, string? LastSeenAt,
    List<string> OrderIds);

/// <summary>
/// What tmax shows for the Küchenpass board: <c>Status</c> is ok / unavailable / incompatible, <c>Message</c> a hint for
/// the two failure states. Orders and sessions are only filled when ok.
/// </summary>
public sealed record KpassBoardResult
{
    public required string Status { get; init; }
    public string? Message { get; init; }
    public string? GeneratedAt { get; init; }
    public KpassRuntimeInfo? Runtime { get; init; }
    public List<KpassOrder> Orders { get; init; } = [];
    public List<KpassActorSession> Sessions { get; init; } = [];

    public static KpassBoardResult Unavailable(string message) => new() { Status = KpassBoardStatus.Unavailable, Message = message };

    public static KpassBoardResult Incompatible(string message) => new() { Status = KpassBoardStatus.Incompatible, Message = message };
}

/// <summary>
/// Parses the stdout of <c>kpass board snapshot</c> (contract <c>kuechenpass.board.snapshot</c>, version 1).
/// Unknown fields are ignored (additive changes keep the version); a different contract or version is rejected.
/// </summary>
public static class KpassBoardParser
{
    public const string Contract = "kuechenpass.board.snapshot";
    public const int SupportedVersion = 1;

    public static KpassBoardResult Parse(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return KpassBoardResult.Incompatible("kpass board snapshot returned no output.");

        JsonNode? root;
        try { root = JsonNode.Parse(stdout.Trim()); }
        catch (JsonException) { return KpassBoardResult.Incompatible("kpass board snapshot did not return valid JSON."); }
        if (root is not JsonObject obj) return KpassBoardResult.Incompatible("kpass board snapshot did not return a JSON object.");

        var contract = Str(obj["contract"]);
        if (contract != Contract)
            return KpassBoardResult.Incompatible($"Unexpected kpass contract '{contract ?? "(none)"}', expected '{Contract}'.");
        var version = Int(obj["contractVersion"]);
        if (version != SupportedVersion)
            return KpassBoardResult.Incompatible(
                $"kpass board contract version {(version?.ToString() ?? "(none)")} is not supported; tmax expects version {SupportedVersion}. Update tmax or kpass.");

        return new KpassBoardResult
        {
            Status = KpassBoardStatus.Ok,
            GeneratedAt = Str(obj["generatedAt"]),
            Runtime = ParseRuntime(obj["runtime"]),
            Orders = Objects(obj["orders"]).Select(ParseOrder).OfType<KpassOrder>().ToList(),
            Sessions = Objects(obj["sessions"]).Select(ParseSession).ToList(),
        };
    }

    private static KpassRuntimeInfo? ParseRuntime(JsonNode? node) =>
        node is JsonObject o ? new KpassRuntimeInfo(Str(o["version"]), Str(o["home"]), Str(o["environment"])) : null;

    /// <summary>Orders without an id cannot be addressed and are skipped rather than guessed.</summary>
    private static KpassOrder? ParseOrder(JsonObject o)
    {
        if (Str(o["id"]) is not { Length: > 0 } id) return null;
        return new KpassOrder
        {
            Id = id,
            Goal = Str(o["goal"]),
            Title = Str(o["title"]),
            Status = Str(o["status"]),
            Environment = Str(o["environment"]),
            OwnerActorId = Str(o["ownerActorId"]),
            ControllerId = Str(o["controllerId"]),
            CopilotSessionIds = Strings(o["copilotSessionIds"]),
            WorktreePaths = Strings(o["worktreePaths"]),
            WorkItemId = Str(o["workItemId"]),
            Steps = Objects(o["steps"]).Select(ParseStep).ToList(),
            ActiveStep = o["activeStep"] is JsonObject active ? ParseStep(active) : null,
            Progress = ParseProgress(o["progress"]),
            CreatedAt = Str(o["createdAt"]),
            UpdatedAt = Str(o["updatedAt"]),
        };
    }

    private static KpassStep ParseStep(JsonObject o) => new(Int(o["index"]), Str(o["title"]), Str(o["status"]), Str(o["note"]));

    private static KpassProgress? ParseProgress(JsonNode? node) =>
        node is JsonObject o && Int(o["completed"]) is { } completed && Int(o["total"]) is { } total
            ? new KpassProgress(completed, total)
            : null;

    private static KpassActorSession ParseSession(JsonObject o) =>
        new(Str(o["actorId"]), Str(o["copilotSessionId"]), Int(o["pid"]), Str(o["cwd"]), Str(o["lastSeenAt"]), Strings(o["orderIds"]));

    private static IEnumerable<JsonObject> Objects(JsonNode? node) =>
        node is JsonArray array ? array.OfType<JsonObject>() : [];

    private static List<string> Strings(JsonNode? node) =>
        node is JsonArray array ? array.Select(Str).OfType<string>().Where(s => s.Length > 0).ToList() : [];

    /// <summary>Strings as-is, numbers as text (work item ids may arrive as either); everything else is "unknown".</summary>
    private static string? Str(JsonNode? node) =>
        node is JsonValue value
            ? value.TryGetValue<string>(out var text) ? text
            : value.GetValueKind() == JsonValueKind.Number ? value.ToJsonString() : null
            : null;

    private static int? Int(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var number)
            ? number
            : null;
}
