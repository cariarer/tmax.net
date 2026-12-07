using System.Text.Json;

namespace Tmax.Core.AiSessions;

/// <summary>Reads the shared Kitchen session history and retains metadata for sessions without a Copilot file.</summary>
public sealed class KitchenSessionHistory : IDisposable
{
    private readonly string _sessionRoot;
    private readonly string _metadataRoot;
    private readonly CopilotMonitor _monitor;
    private readonly Action<string, Exception> _reportError;
    private Dictionary<string, SessionSummary> _previous = [];
    private readonly Dictionary<string, SessionSummary> _pending = [];

    public KitchenSessionHistory(string kitchenRoot, string metadataRoot, Action<string, Exception> reportError)
    {
        _sessionRoot = Path.Combine(kitchenRoot, "user", "copilot", "session-state");
        _metadataRoot = metadataRoot;
        _monitor = new CopilotMonitor(_sessionRoot);
        _reportError = reportError;
    }

    public List<SessionSummary> Read(IReadOnlyCollection<SessionSummary> live)
    {
        var current = live.ToDictionary(session => session.Id);
        foreach (var session in _previous.Values.Where(session => !current.ContainsKey(session.Id)))
        {
            if (!Guid.TryParse(session.Id, out _)) continue;
            var directory = Path.Combine(_sessionRoot, session.Id);
            if (!File.Exists(Path.Combine(directory, "workspace.yaml")) &&
                !File.Exists(Path.Combine(directory, "events.jsonl")))
                _pending[session.Id] = session;
        }
        _previous = current;

        foreach (var session in _pending.Values.ToList())
        {
            var directory = Path.Combine(_sessionRoot, session.Id);
            if (current.ContainsKey(session.Id) ||
                File.Exists(Path.Combine(directory, "workspace.yaml")) ||
                File.Exists(Path.Combine(directory, "events.jsonl")) || Save(session))
                _pending.Remove(session.Id);
        }

        _monitor.InvalidateCache();
        var history = _monitor.Scan(1000).Select(session => session with
        {
            Kitchen = true,
            KitchenLive = false,
            Status = SessionStatus.Idle,
            FirstPrompt = null,
            LatestPrompt = null,
            LatestPromptTime = null,
        }).ToDictionary(session => session.Id);

        try
        {
            var files = Directory.Exists(_metadataRoot)
                ? Directory.EnumerateFiles(_metadataRoot, "*.json")
                : [];
            foreach (var file in files)
            {
                try
                {
                    var item = JsonSerializer.Deserialize<Metadata>(File.ReadAllText(file));
                    if (item is null || !Guid.TryParse(item.Id, out _) ||
                        Path.GetFileNameWithoutExtension(file) != item.Id ||
                        string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.Cwd) ||
                        !Path.IsPathFullyQualified(item.Cwd) || item.EndedAt <= 0)
                        throw new JsonException("Invalid kitchen session metadata.");
                    history.TryAdd(item.Id, new SessionSummary
                    {
                        Id = item.Id, Provider = "copilot", Kitchen = true, KitchenLive = false,
                        Cwd = item.Cwd, Summary = item.Name, LastActivityTime = item.EndedAt,
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    _reportError(file, ex);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _reportError(_metadataRoot, ex);
        }
        foreach (var session in _pending.Values)
            history.TryAdd(session.Id, session with { Kitchen = true, KitchenLive = false, Goal = null, Status = SessionStatus.Idle });
        return history.Values.ToList();
    }

    public List<SessionSummary> ReconcileLive(string registryRoot, IReadOnlyCollection<SessionSummary> live)
    {
        var current = live.ToDictionary(session => session.Id);
        foreach (var session in _previous.Values.Where(session => !current.ContainsKey(session.Id)))
        {
            var ended = KitchenLiveRegistry.IsEnded(registryRoot, session.Id);
            if (ended != true) current.Add(session.Id, session);
            if (ended is null)
                _reportError(Path.Combine(registryRoot, session.Id + ".json"),
                    new InvalidDataException("Cannot determine whether the kitchen session has ended."));
        }
        return current.Values.ToList();
    }

    private bool Save(SessionSummary session)
    {
        var path = Path.Combine(_metadataRoot, session.Id + ".json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_metadataRoot);
            var metadata = new Metadata(session.Id, session.Summary, session.Cwd, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            File.WriteAllText(temporary, JsonSerializer.Serialize(metadata));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _reportError(path, ex);
            return false;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _reportError(temporary, ex); }
        }
    }

    public void Dispose() => _monitor.Dispose();

    private sealed record Metadata(string Id, string Name, string Cwd, double EndedAt);
}
