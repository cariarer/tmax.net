namespace Tmax.Core.AiSessions;

public sealed class KitchenSessionCatalog : ISessionMonitorEvents
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Dictionary<string, SessionSummary>> _files = [];
    private readonly HashSet<FileScan> _scans = [];
    private readonly Dictionary<string, SessionSummary> _live = [];

    public event Action<SessionSummary>? SessionAdded;
    public event Action<SessionSummary>? SessionUpdated;
    public event Action<string>? SessionRemoved;

    public FileScan BeginFileScan()
    {
        lock (_lock)
        {
            var scan = new FileScan(this);
            _scans.Add(scan);
            return scan;
        }
    }

    /// <summary>Replaces all live kitchen sessions with the current registry contents.</summary>
    public void SetLiveSessions(IEnumerable<SessionSummary> sessions)
    {
        var next = sessions.ToDictionary(session => session.Id);
        lock (_lock)
        {
            foreach (var id in _live.Keys.Union(next.Keys).ToList())
            {
                var before = Effective(id);
                if (next.TryGetValue(id, out var session)) _live[id] = session with { Kitchen = true };
                else _live.Remove(id);
                Publish(id, before);
            }
        }
    }

    public void SetFile(SessionSummary session)
    {
        lock (_lock) SetFile(session, null);
    }

    public List<SessionSummary> ApplyFileSnapshot(FileScan scan, IEnumerable<SessionSummary> scanned)
    {
        var files = scanned.ToList();
        var included = files.Select(session => (session.Id, Source: FileSource(session))).ToHashSet();
        lock (_lock)
        {
            ApplyScannedFiles(scan, files);
            foreach (var id in _files.Keys.ToList())
            {
                var before = Effective(id);
                var sources = _files[id];
                foreach (var source in sources.Keys.Where(source => !included.Contains((id, source)) &&
                    !scan.Changed.Contains((id, source))).ToList())
                {
                    sources.Remove(source);
                    MarkFileChanged(id, source, scan);
                }
                if (sources.Count == 0) _files.Remove(id);
                Publish(id, before);
            }
            return Snapshot();
        }
    }

    public List<SessionSummary> ApplyFileMatches(FileScan scan, IEnumerable<SessionSummary> scanned)
    {
        var files = scanned.ToList();
        lock (_lock)
        {
            ApplyScannedFiles(scan, files);
            return Snapshot();
        }
    }

    public void RemoveFile(string id, string? wslDistro = null)
    {
        lock (_lock)
        {
            var before = Effective(id);
            var source = wslDistro ?? "";
            MarkFileChanged(id, source, null);
            if (!_files.TryGetValue(id, out var sources) || !sources.Remove(source)) return;
            if (sources.Count == 0) _files.Remove(id);
            Publish(id, before);
        }
    }

    public void ForgetWslFiles()
    {
        lock (_lock)
        {
            foreach (var scan in _scans) scan.WslStopped = true;
            foreach (var id in _files.Keys.ToList())
            {
                var before = Effective(id);
                var sources = _files[id];
                foreach (var source in sources.Keys.Where(source => source.Length > 0).ToList())
                {
                    sources.Remove(source);
                    MarkFileChanged(id, source, null);
                }
                if (sources.Count == 0) _files.Remove(id);
                Publish(id, before);
            }
        }
    }

    public List<SessionSummary> Sessions()
    {
        lock (_lock) return Snapshot();
    }

    public List<SessionSummary> LiveSessions()
    {
        lock (_lock) return _live.Keys.Select(id => Effective(id)!).ToList();
    }

    private List<SessionSummary> Snapshot() =>
        _files.Keys.Concat(_live.Keys).Distinct().Select(id => Effective(id)!).ToList();

    private void ApplyScannedFiles(FileScan scan, IEnumerable<SessionSummary> files)
    {
        if (!_scans.Contains(scan)) throw new InvalidOperationException("The file scan is no longer active.");
        foreach (var session in files)
        {
            var source = FileSource(session);
            if (!scan.Changed.Contains((session.Id, source)) && !(scan.WslStopped && source.Length > 0))
                SetFile(session, scan);
        }
    }

    private SessionSummary? Effective(string id)
    {
        _files.TryGetValue(id, out var sources);
        var file = sources?.GetValueOrDefault("") ?? sources?.OrderBy(pair => pair.Key, StringComparer.Ordinal).FirstOrDefault().Value;
        if (!_live.TryGetValue(id, out var live)) return file;
        if (file is null) return live;
        return file with
        {
            Kitchen = true,
            Cwd = live.Cwd,
            Summary = live.Summary,
            Status = live.Status,
            LastActivityTime = Math.Max(file.LastActivityTime, live.LastActivityTime),
        };
    }

    private void Publish(string id, SessionSummary? before)
    {
        var after = Effective(id);
        if (after == before) return;
        if (after is null) SessionRemoved?.Invoke(id);
        else if (before is null) SessionAdded?.Invoke(after);
        else SessionUpdated?.Invoke(after);
    }

    private static string FileSource(SessionSummary session) => session.Wsl == true ? session.WslDistro ?? "" : "";

    private void SetFile(SessionSummary session, FileScan? scan)
    {
        var before = Effective(session.Id);
        if (!_files.TryGetValue(session.Id, out var sources)) _files[session.Id] = sources = [];
        var source = FileSource(session);
        sources[source] = session;
        MarkFileChanged(session.Id, source, scan);
        Publish(session.Id, before);
    }

    private void MarkFileChanged(string id, string source, FileScan? origin)
    {
        foreach (var scan in _scans)
            if (scan != origin) scan.Changed.Add((id, source));
    }

    public sealed class FileScan(KitchenSessionCatalog owner) : IDisposable
    {
        internal HashSet<(string Id, string Source)> Changed { get; } = [];
        internal bool WslStopped { get; set; }

        public void Dispose()
        {
            lock (owner._lock) owner._scans.Remove(this);
        }
    }
}
