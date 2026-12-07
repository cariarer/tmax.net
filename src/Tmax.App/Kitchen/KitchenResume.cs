using System.Text.Json.Nodes;
using Tmax.Core.AiSessions;

namespace Tmax.App.Kitchen;

public sealed record KitchenResume(string SessionId, string Mode, string WorktreePath)
{
    internal static KitchenResume? FromSession(SessionSummary session) =>
        session.KitchenLive == true && Guid.TryParseExact(session.Id, "D", out _) &&
        session.KitchenMode is "dev" or "release" &&
        session.KitchenWorktreePath is { } path && Path.IsPathFullyQualified(path)
            ? new(session.Id, session.KitchenMode, path) : null;

    // Capture before PTYs are disposed: renderer unload cannot reliably finish an RPC save.
    internal static void Capture(JsonNode? snapshot, IEnumerable<SessionSummary> liveSessions)
    {
        if (snapshot is not JsonObject) return;
        var byPane = liveSessions.Where(s => s.KitchenPaneId is not null)
            .GroupBy(s => s.KitchenPaneId!).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => FromSession(group.Single()));
        Visit(snapshot?["tree"]);
        Visit(snapshot?["floating"]);
        Visit(snapshot?["workspaces"]);

        void Visit(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                if (obj["terminal"] is JsonObject terminal && terminal["paneId"] is JsonValue pane &&
                    pane.TryGetValue<string>(out var paneId) && paneId is not null)
                {
                    var resume = byPane.GetValueOrDefault(paneId);
                    terminal["kitchenResume"] = resume is null ? null : new JsonObject
                    {
                        ["sessionId"] = resume.SessionId,
                        ["mode"] = resume.Mode,
                        ["worktreePath"] = resume.WorktreePath,
                    };
                    if (resume is not null)
                    {
                        terminal["aiSessionId"] = resume.SessionId;
                        terminal["startupCommand"] = "";
                    }
                }
                foreach (var property in obj.ToList()) Visit(property.Value);
            }
            else if (node is JsonArray array)
                foreach (var child in array) Visit(child);
        }
    }
}
