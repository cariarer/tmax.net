using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tmax.Core.AiSessions;

namespace Tmax.Core.Tests;

public sealed class AiSessionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tmax-ai-").FullName;
    private static string Now(int offsetSeconds = 0) => DateTimeOffset.UtcNow.AddSeconds(offsetSeconds).ToString("O");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TestDirs.Delete(_dir);
    }

    private string WriteJsonl(string path, params object[] lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join('\n', lines.Select(l => JsonSerializer.Serialize(l))) + "\n");
        return path;
    }

    private string Tmp(string name) => Path.Combine(_dir, name + ".jsonl");

    [Fact]
    public void Kitchen_session_overlays_file_updates_and_falls_back_when_it_ends()
    {
        var catalog = new KitchenSessionCatalog();
        var added = new List<SessionSummary>();
        var updated = new List<SessionSummary>();
        var removed = new List<string>();
        catalog.SessionAdded += added.Add;
        catalog.SessionUpdated += updated.Add;
        catalog.SessionRemoved += removed.Add;
        var file = new SessionSummary
        {
            Id = "session-1",
            Provider = "copilot",
            Cwd = _dir,
            Summary = "Original",
            FirstPrompt = "Existing prompt",
            MessageCount = 1,
        };
        catalog.SetFile(file);
        catalog.SetLiveSessions([Live(file.Id, "calm-kitchen", SessionStatus.Thinking)]);
        catalog.SetFile(file with { Status = SessionStatus.ExecutingTool, MessageCount = 2 });

        var live = Assert.Single(catalog.Sessions());
        Assert.True(live.Kitchen);
        Assert.Equal("calm-kitchen", live.Summary);
        Assert.Equal(SessionStatus.Thinking, live.Status);
        Assert.Equal(2, live.MessageCount);
        Assert.Equal("Existing prompt", live.FirstPrompt);
        Assert.Single(added);

        catalog.SetLiveSessions([]);

        var fallback = Assert.Single(catalog.Sessions());
        Assert.Null(fallback.Kitchen);
        Assert.Equal(SessionStatus.ExecutingTool, fallback.Status);
        Assert.Equal(2, fallback.MessageCount);
        Assert.Equal(fallback, updated[^1]);
        Assert.Empty(removed);
    }

    [Fact]
    public void Removing_a_file_session_keeps_live_kitchen_session_until_it_ends()
    {
        var catalog = new KitchenSessionCatalog();
        var removed = new List<string>();
        catalog.SessionRemoved += removed.Add;
        var file = new SessionSummary { Id = "session-1", Provider = "copilot", Cwd = _dir };
        catalog.SetFile(file);
        catalog.SetLiveSessions([Live(file.Id, "calm-kitchen", SessionStatus.Thinking)]);

        catalog.RemoveFile(file.Id);
        Assert.True(Assert.Single(catalog.Sessions()).Kitchen);
        Assert.Empty(removed);

        catalog.SetLiveSessions([]);
        Assert.Empty(catalog.Sessions());
        Assert.Equal(["session-1"], removed);
    }

    [Theory]
    [InlineData(true, "native")]
    [InlineData(false, "wsl")]
    public void Removing_one_file_source_preserves_the_other_after_a_kitchen_ends(bool removeWsl, string remaining)
    {
        var catalog = new KitchenSessionCatalog();
        var native = new SessionSummary { Id = "session-1", Provider = "copilot", Summary = "native" };
        var wsl = native with { Summary = "wsl", Wsl = true, WslDistro = "Ubuntu" };
        catalog.SetFile(native);
        catalog.SetFile(wsl);
        catalog.SetLiveSessions([Live(native.Id, "kitchen", SessionStatus.Thinking)]);

        catalog.RemoveFile(native.Id, removeWsl ? "Ubuntu" : null);
        catalog.SetLiveSessions([]);

        Assert.Equal(remaining, Assert.Single(catalog.Sessions()).Summary);
    }

    [Fact]
    public void A_limited_scan_does_not_remove_sessions_loaded_by_another_window()
    {
        var catalog = new KitchenSessionCatalog();
        var removed = new List<string>();
        catalog.SessionRemoved += removed.Add;
        var native = new SessionSummary { Id = "native", Provider = "copilot" };
        var wsl = new SessionSummary { Id = "wsl", Provider = "copilot", Wsl = true, WslDistro = "Ubuntu" };
        using (var first = catalog.BeginFileScan())
            catalog.ApplyFileSnapshot(first, [native, wsl]);

        using var scan = catalog.BeginFileScan();
        var result = catalog.ApplyFileSnapshot(scan, []);

        Assert.Empty(result);
        Assert.Empty(removed);
        Assert.Contains(catalog.Sessions(), session => session.Id == "native");
        Assert.Contains(catalog.Sessions(), session => session.Id == "wsl");

        catalog.RemoveFile("wsl", "Ubuntu");
        Assert.Equal(["wsl"], removed);
    }

    [Fact]
    public void A_file_update_during_a_scan_is_not_discarded_by_the_older_snapshot()
    {
        var catalog = new KitchenSessionCatalog();
        var file = new SessionSummary { Id = "session-1", Provider = "copilot", Summary = "updated" };
        using var scan = catalog.BeginFileScan();

        catalog.SetFile(file);
        catalog.ApplyFileSnapshot(scan, []);
        catalog.SetLiveSessions([Live(file.Id, "kitchen", SessionStatus.Thinking)]);
        catalog.SetLiveSessions([]);

        Assert.Equal("updated", Assert.Single(catalog.Sessions()).Summary);
    }

    [Fact]
    public void A_file_removed_during_a_scan_is_not_restored_from_its_older_snapshot()
    {
        var catalog = new KitchenSessionCatalog();
        var file = new SessionSummary { Id = "session-1", Provider = "copilot" };
        catalog.SetFile(file);
        using var scan = catalog.BeginFileScan();

        catalog.RemoveFile(file.Id);
        var result = catalog.ApplyFileSnapshot(scan, [file]);

        Assert.Empty(result);
        Assert.Empty(catalog.Sessions());
    }

    [Fact]
    public void A_file_removed_during_a_search_is_not_restored_from_its_older_results()
    {
        var catalog = new KitchenSessionCatalog();
        var file = new SessionSummary { Id = "session-1", Provider = "copilot" };
        catalog.SetFile(file);
        using var search = catalog.BeginFileScan();

        catalog.RemoveFile(file.Id);
        var result = catalog.ApplyFileMatches(search, [file]);

        Assert.Empty(result);
        Assert.Empty(catalog.Sessions());
    }

    [Fact]
    public void Stopping_wsl_monitoring_does_not_restore_an_unwatched_file_when_a_kitchen_ends()
    {
        var catalog = new KitchenSessionCatalog();
        var file = new SessionSummary { Id = "session-1", Provider = "copilot", Wsl = true, WslDistro = "Ubuntu" };
        catalog.SetFile(file);
        catalog.SetLiveSessions([Live(file.Id, "kitchen", SessionStatus.Thinking)]);

        catalog.ForgetWslFiles();
        catalog.SetLiveSessions([]);

        Assert.Empty(catalog.Sessions());
    }

    [Fact]
    public void Stopping_wsl_monitoring_publishes_removal_for_a_wsl_only_session()
    {
        var catalog = new KitchenSessionCatalog();
        var file = new SessionSummary { Id = "session-1", Provider = "copilot", Wsl = true, WslDistro = "Ubuntu" };
        catalog.SetFile(file);
        var removed = new List<string>();
        catalog.SessionRemoved += removed.Add;

        catalog.ForgetWslFiles();

        Assert.Equal([file.Id], removed);
        Assert.Empty(catalog.Sessions());
    }

    [Fact]
    public void Stopping_wsl_monitoring_keeps_an_unchanged_native_session_without_events()
    {
        var catalog = new KitchenSessionCatalog();
        var native = new SessionSummary { Id = "session-1", Provider = "copilot", Summary = "native" };
        catalog.SetFile(native with { Wsl = true, WslDistro = "Ubuntu", Summary = "wsl" });
        catalog.SetFile(native);
        var updated = new List<SessionSummary>();
        var removed = new List<string>();
        catalog.SessionUpdated += updated.Add;
        catalog.SessionRemoved += removed.Add;

        catalog.ForgetWslFiles();

        Assert.Equal(native, Assert.Single(catalog.Sessions()));
        Assert.Empty(updated);
        Assert.Empty(removed);
    }

    private static SessionSummary Live(string id, string name, string status = SessionStatus.Thinking) =>
        new() { Id = id, Provider = "copilot", Cwd = "C:\\work", Summary = name, Status = status };

    private static readonly DateTimeOffset LauncherStart = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);

    private string WriteKitchen(string id, string status = "starting", int? cliPid = null, int schemaVersion = 1, string? fileId = null, string? workingDirectory = null,
        string? tmaxPaneId = null, string? launchMode = null, string? worktreePath = null)
    {
        var root = Path.Combine(_dir, "live-sessions");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, (fileId ?? id) + ".json"), JsonSerializer.Serialize(new
        {
            schemaVersion, provider = "gizmos-kitchen", sessionId = id, name = "calm-kitchen", cwd = workingDirectory ?? _dir,
            worktreePath, tmaxPaneId, launchMode, environment = "release", status,
            startedAt = "2026-11-28T10:00:01.000Z", updatedAt = "2026-11-28T10:05:00.000Z",
            launcherProcessId = 100, launcherProcessStart = "2026-11-28T10:00:00.400Z",
            cliProcessId = cliPid, cliProcessStart = cliPid is null ? null : "2026-11-28T10:00:02.000Z",
        }));
        return root;
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("release")]
    public void Kitchen_registry_and_catalog_preserve_exact_terminal_launch_identity(string mode)
    {
        var id = Guid.NewGuid().ToString();
        var root = WriteKitchen(id, tmaxPaneId: "pane-6", launchMode: mode, worktreePath: mode == "dev" ? _dir : null);
        var live = Assert.Single(KitchenLiveRegistry.Read(root, _ => LauncherStart));
        var catalog = new KitchenSessionCatalog();
        catalog.SetFile(Live(id, "file summary"));
        catalog.SetLiveSessions([live]);

        var session = Assert.Single(catalog.Sessions());
        Assert.Equal("pane-6", session.KitchenPaneId);
        Assert.Equal(mode, session.KitchenMode);
        Assert.Equal(_dir, session.KitchenWorktreePath);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("../other-pane")]
    [InlineData("pane\n")]
    public void Kitchen_registry_does_not_bind_legacy_or_invalid_pane_metadata(string? pane)
    {
        var root = WriteKitchen("session-1", tmaxPaneId: pane, launchMode: "auto", worktreePath: "relative");
        var session = Assert.Single(KitchenLiveRegistry.Read(root, _ => LauncherStart));

        Assert.Null(session.KitchenPaneId);
        Assert.Null(session.KitchenMode);
        Assert.Null(session.KitchenWorktreePath);
    }

    [Fact]
    public void Kitchen_registry_maps_a_live_entry_to_a_session()
    {
        var root = WriteKitchen("session-1");
        File.WriteAllText(Path.Combine(root, ".abc.tmp"), "{");

        var session = Assert.Single(KitchenLiveRegistry.Read(root, pid => pid == 100 ? LauncherStart : null));

        Assert.Equal("session-1", session.Id);
        Assert.Equal("copilot", session.Provider);
        Assert.True(session.Kitchen);
        Assert.Equal(_dir, session.Cwd);
        Assert.Equal("calm-kitchen", session.Summary);
        Assert.Equal(SessionStatus.Idle, session.Status);
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 10, 5, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), session.LastActivityTime);
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 10, 0, 1, TimeSpan.Zero).ToUnixTimeMilliseconds(), session.CreatedAt);
    }

    [Theory]
    [InlineData("waitingForUser", SessionStatus.WaitingForUser)]
    [InlineData("executingTool", SessionStatus.ExecutingTool)]
    public void Kitchen_registry_keeps_the_reported_status(string status, string expected)
    {
        var root = WriteKitchen("session-1", status);

        Assert.Equal(expected, Assert.Single(KitchenLiveRegistry.Read(root, _ => LauncherStart)).Status);
    }

    [Fact]
    public void Kitchen_goal_tracks_session_task_and_ignores_ambiguous_homes()
    {
        var id = Guid.NewGuid().ToString();
        var root = WriteKitchen(id);
        var state = Path.Combine(_dir, "homes", "release-current", "harness", "state");
        var taskDir = Path.Combine(state, "session-task");
        var deliveryDir = Path.Combine(state, "delivery-context");
        var runs = Path.Combine(_dir, "homes", "release-current", ".kitchen", "runs");
        Directory.CreateDirectory(runs);
        File.WriteAllText(Path.Combine(runs, "run.json"),
            JsonSerializer.Serialize(new { processId = 100, processStart = LauncherStart.UtcTicks.ToString() }));
        Directory.CreateDirectory(taskDir);
        Directory.CreateDirectory(deliveryDir);
        var task = Path.Combine(taskDir, id + ".json");
        var delivery = Path.Combine(deliveryDir, id + ".json");
        File.WriteAllText(delivery, """{"orderId":"order","controllerId":"owner","goal":"Release"}""");
        Assert.Equal("Release", Assert.Single(KitchenLiveRegistry.Read(root, _ => LauncherStart)).Goal);

        File.WriteAllText(task, """{"title":"Build","additionalTasks":1}""");
        Assert.Equal("Build und 1 weitere Aufgabe", Assert.Single(KitchenLiveRegistry.Read(root, _ => LauncherStart)).Goal);
        File.WriteAllText(task, """{"title":"Review","additionalTasks":0}""");
        Assert.Equal("Review", Assert.Single(KitchenLiveRegistry.Read(root, _ => LauncherStart)).Goal);

        var other = Path.Combine(_dir, "homes", "release-old", "harness", "state", "session-task");
        var otherRuns = Path.Combine(_dir, "homes", "release-old", ".kitchen", "runs");
        Directory.CreateDirectory(other);
        Directory.CreateDirectory(otherRuns);
        File.WriteAllText(Path.Combine(otherRuns, "run.json"),
            JsonSerializer.Serialize(new { processId = 100, processStart = LauncherStart.UtcTicks.ToString() }));
        File.WriteAllText(Path.Combine(other, id + ".json"), """{"title":"Other","additionalTasks":0}""");
        Assert.Null(Assert.Single(KitchenLiveRegistry.Read(root, _ => LauncherStart)).Goal);
        File.Delete(Path.Combine(other, id + ".json"));
        File.Delete(task);
        File.Delete(delivery);
        Assert.Null(Assert.Single(KitchenLiveRegistry.Read(root, _ => LauncherStart)).Goal);
    }

    [Fact]
    public void Kitchen_history_keeps_only_minimal_metadata_without_a_session_file()
    {
        var id = Guid.NewGuid().ToString();
        var metadata = Path.Combine(_dir, "completed");
        var errors = new List<Exception>();
        var live = Live(id, "calm-kitchen") with { Cwd = _dir, Goal = "Private task" };
        using (var history = new KitchenSessionHistory(_dir, metadata, (_, error) => errors.Add(error)))
        {
            Assert.Empty(history.Read([live]));
            var completed = Assert.Single(history.Read([]));
            Assert.False(completed.KitchenLive);
            Assert.Null(completed.Goal);
        }

        var json = File.ReadAllText(Path.Combine(metadata, id + ".json"));
        Assert.DoesNotContain("Private task", json);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(4, document.RootElement.EnumerateObject().Count());
        using var reopened = new KitchenSessionHistory(_dir, metadata, (_, error) => errors.Add(error));
        Assert.Equal("calm-kitchen", Assert.Single(reopened.Read([])).Summary);
        Assert.Empty(errors);
    }

    [Fact]
    public void Kitchen_history_uses_existing_session_files_without_writing_fallback()
    {
        var id = Guid.NewGuid().ToString();
        var metadata = Path.Combine(_dir, "completed");
        var directory = Path.Combine(_dir, "user", "copilot", "session-state", id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "workspace.yaml"),
            $"cwd: {_dir}\nname: calm-kitchen\nuser_named: true\n");
        var errors = new List<Exception>();
        using var history = new KitchenSessionHistory(_dir, metadata, (_, error) => errors.Add(error));
        history.Read([Live(id, "calm-kitchen") with { Cwd = _dir }]);
        var completed = Assert.Single(history.Read([]));
        Assert.Equal("calm-kitchen", completed.Summary);
        Assert.False(completed.KitchenLive);
        Assert.False(Directory.Exists(metadata));
        Assert.Empty(errors);
    }

    [Fact]
    public void Kitchen_catalog_publishes_end_as_a_completed_update()
    {
        var catalog = new KitchenSessionCatalog();
        var updated = new List<SessionSummary>();
        var removed = new List<string>();
        catalog.SessionUpdated += updated.Add;
        catalog.SessionRemoved += removed.Add;
        var session = Live("session-1", "calm-kitchen") with { Goal = "Task" };
        catalog.SetKitchenSessions([session], []);
        catalog.SetKitchenSessions([], [session]);
        var ended = Assert.Single(updated);
        Assert.False(ended.KitchenLive);
        Assert.Null(ended.Goal);
        Assert.Empty(removed);
    }

    [Fact]
    public void Kitchen_registry_skips_relative_working_directories()
    {
        var root = WriteKitchen("relative-cwd", workingDirectory: "relative");

        Assert.Empty(KitchenLiveRegistry.Read(root, _ => LauncherStart));
    }

    [Fact]
    public void Kitchen_registry_skips_dead_reused_and_invalid_entries()
    {
        var root = WriteKitchen("reused-pid");
        Assert.Empty(KitchenLiveRegistry.Read(root, _ => LauncherStart.AddSeconds(1.5)));
        Assert.Empty(KitchenLiveRegistry.Read(root, _ => null));

        File.Delete(Path.Combine(root, "reused-pid.json"));
        WriteKitchen("cli-dead", cliPid: 200);
        WriteKitchen("future", schemaVersion: 2);
        WriteKitchen("renamed", fileId: "other");
        WriteKitchen("bad-status", "ended");
        File.WriteAllText(Path.Combine(root, "broken.json"), "{");
        Assert.Empty(KitchenLiveRegistry.Read(root, pid => pid == 100 ? LauncherStart : null));

        Assert.Single(KitchenLiveRegistry.Read(root, pid => pid == 100 ? LauncherStart : LauncherStart.AddSeconds(1.6)));
        Assert.Empty(KitchenLiveRegistry.Read(Path.Combine(_dir, "missing"), _ => LauncherStart));
    }

    [Fact]
    public void Live_session_snapshot_publishes_only_real_changes()
    {
        var catalog = new KitchenSessionCatalog();
        var added = new List<SessionSummary>();
        var updated = new List<SessionSummary>();
        var removed = new List<string>();
        catalog.SessionAdded += added.Add;
        catalog.SessionUpdated += updated.Add;
        catalog.SessionRemoved += removed.Add;

        catalog.SetLiveSessions([Live("a", "one")]);
        catalog.SetLiveSessions([Live("a", "one")]);
        catalog.SetLiveSessions([Live("a", "one", SessionStatus.WaitingForUser), Live("b", "two")]);
        catalog.SetLiveSessions([Live("b", "two")]);

        Assert.Equal(["a", "b"], added.Select(s => s.Id));
        Assert.Equal(SessionStatus.WaitingForUser, Assert.Single(updated).Status);
        Assert.Equal(["a"], removed);
        Assert.True(Assert.Single(catalog.LiveSessions()).Kitchen);
    }

    // ── Ported from tests/unit/main/task-176-ai-session-parser-status.test.ts (GH #118) ──

    [Fact]
    public void Copilot_turn_end_resets_pending_tools()
    {
        var f = WriteJsonl(Tmp("c1"), new { type = "session.start", timestamp = Now() }, new { type = "assistant.turn_start", timestamp = Now() },
            new { type = "tool.execution_start", timestamp = Now() }, new { type = "tool.execution_start", timestamp = Now() },
            new { type = "assistant.turn_end", timestamp = Now() });
        var r = CopilotParser.Parse(f)!;
        Assert.Equal(0, r.PendingToolCalls);
        Assert.NotEqual(SessionStatus.ExecutingTool, r.Status);
    }

    [Fact]
    public void Copilot_resume_zeros_pending_tools()
    {
        var f = WriteJsonl(Tmp("c2"), new { type = "tool.execution_start", timestamp = Now() }, new { type = "session.resume", timestamp = Now() });
        Assert.Equal(0, CopilotParser.Parse(f)!.PendingToolCalls);
    }

    [Fact]
    public void Copilot_stale_busy_session_is_idle()
    {
        var f = WriteJsonl(Tmp("c3"), new { type = "session.start", timestamp = Now(-60) }, new { type = "tool.execution_start", timestamp = Now(-60) });
        Assert.Equal(SessionStatus.Idle, CopilotParser.Parse(f)!.Status);
    }

    [Fact]
    public void Copilot_fresh_tool_call_is_executing()
    {
        var f = WriteJsonl(Tmp("c4"), new { type = "session.start", timestamp = Now() }, new { type = "assistant.turn_start", timestamp = Now() },
            new { type = "tool.execution_start", timestamp = Now() });
        var r = CopilotParser.Parse(f)!;
        Assert.Equal(SessionStatus.ExecutingTool, r.Status);
        Assert.Equal(1, r.PendingToolCalls);
    }

    [Fact]
    public void Claude_progress_after_end_turn_clears_waiting()
    {
        var f = WriteJsonl(Tmp("a1"), new { type = "user", timestamp = Now(), message = new { content = "hi" } },
            new { type = "assistant", timestamp = Now(), stop_reason = "end_turn" }, new { type = "progress", timestamp = Now() });
        Assert.NotEqual(SessionStatus.WaitingForUser, ClaudeCodeParser.Parse(f)!.Status);
    }

    [Fact]
    public void Claude_end_turn_alone_is_waiting()
    {
        var f = WriteJsonl(Tmp("a2"), new { type = "user", timestamp = Now(), message = new { content = "hi" } },
            new { type = "assistant", timestamp = Now(), stop_reason = "end_turn" });
        Assert.Equal(SessionStatus.WaitingForUser, ClaudeCodeParser.Parse(f)!.Status);
    }

    [Fact]
    public void Claude_assistant_after_end_turn_clears_waiting()
    {
        var f = WriteJsonl(Tmp("a3"), new { type = "user", timestamp = Now(), message = new { content = "hi" } },
            new { type = "assistant", timestamp = Now(), stop_reason = "end_turn" }, new { type = "assistant", timestamp = Now(), model = "claude" });
        Assert.NotEqual(SessionStatus.WaitingForUser, ClaudeCodeParser.Parse(f)!.Status);
    }

    // ── Claude Code ──

    private const string ClaudeId = "11111111-2222-3333-4444-555555555555";

    private string ClaudeSession(string root, params object[] lines) =>
        WriteJsonl(Path.Combine(root, "-proj", ClaudeId + ".jsonl"), lines);

    [Fact]
    public void Claude_parser_reads_meta_prompts_tools_and_appends_incrementally()
    {
        var f = ClaudeSession(Path.Combine(_dir, "claude"),
            new { type = "user", timestamp = Now(), sessionId = ClaudeId, cwd = "/home/u/repo", gitBranch = "main", slug = "calm-river",
                message = new { content = "<command-name>/review</command-name><command-args>pr 5</command-args>please" } },
            new { type = "assistant", timestamp = Now(), message = new { model = "claude-x", content = new object[] { new { type = "tool_use" }, new { type = "tool_use" } } } });

        var r = ClaudeCodeParser.Parse(f)!;
        Assert.Equal(ClaudeId, r.SessionId);
        Assert.Equal("/home/u/repo", r.Cwd);
        Assert.Equal("/review — please", r.FirstPrompt);
        Assert.Equal(2, r.ToolCallCount);
        Assert.Equal("claude-x", r.Model);

        // Partial line at the end is not consumed until it is complete.
        File.AppendAllText(f, JsonSerializer.Serialize(new { type = "user", timestamp = Now(), message = new { content = "second" } }) + "\n{\"type\":\"us");
        r = ClaudeCodeParser.Parse(f)!;
        Assert.Equal(2, r.MessageCount);
        Assert.Equal("second", r.LatestPrompt);
        File.AppendAllText(f, "er\",\"message\":{\"content\":\"third\"}}\n");
        Assert.Equal("third", ClaudeCodeParser.Parse(f)!.LatestPrompt);
    }

    [Fact]
    public void Claude_transcript_has_both_sides_and_skips_meta()
    {
        var f = ClaudeSession(Path.Combine(_dir, "claude2"),
            new { type = "user", timestamp = Now(), sessionId = ClaudeId, message = new { content = "Fix the bug" } },
            new { type = "user", timestamp = Now(), message = new { content = "<system-reminder>x</system-reminder>" } },
            new { type = "assistant", timestamp = Now(), message = new { content = new object[] { new { type = "text", text = "Done." } } } });
        var t = ClaudeCodeParser.Transcript(f);
        Assert.Equal([("user", "Fix the bug"), ("assistant", "Done.")], t.Select(e => (e.Role, e.Text)));
        Assert.Equal(["Fix the bug"], ClaudeCodeParser.ExtractPrompts(f));
    }

    [Fact]
    public async Task Claude_monitor_scans_and_reports_new_and_changed_sessions()
    {
        var root = Path.Combine(_dir, "claude3");
        ClaudeSession(root, new { type = "user", timestamp = Now(), sessionId = ClaudeId, cwd = "/x/proj", message = new { content = "first ask" } });
        using var monitor = new ClaudeCodeMonitor(Path.GetFullPath(root));
        var events = new ConcurrentQueue<string>();
        monitor.SessionAdded += s => events.Enqueue("added:" + s.Id);
        monitor.SessionUpdated += s => events.Enqueue($"updated:{s.Status}");

        var list = monitor.Scan();
        var s = Assert.Single(list);
        Assert.Equal("first ask", s.Summary);
        Assert.Equal("claude-code", s.Provider);
        Assert.Single(monitor.Search("FIRST AND proj"));
        Assert.Empty(monitor.Search("first NOT proj"));

        monitor.StartWatching();
        const string otherId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        WriteJsonl(Path.Combine(root, "-proj", otherId + ".jsonl"), new { type = "user", timestamp = Now(), sessionId = otherId, message = new { content = "new one" } });
        File.AppendAllText(Path.Combine(root, "-proj", ClaudeId + ".jsonl"),
            JsonSerializer.Serialize(new { type = "assistant", timestamp = Now(), stop_reason = "end_turn" }) + "\n");

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((!events.Contains("added:" + otherId) || !events.Contains("updated:waitingForUser")) && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.Contains("added:" + otherId, events);
        Assert.Contains("updated:waitingForUser", events);
    }

    // ── Copilot ──

    [Fact]
    public void Copilot_workspace_yaml_and_user_named_sessions()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_dir, "ws", "sess-1")).FullName;
        File.WriteAllText(Path.Combine(dir, "workspace.yaml"), "cwd: /home/u/app\nrepository: org/app\nbranch: dev\nsummary: >\n  Fix login\n  flow\ncreated_at: 2026-11-01T10:00:00Z\n");
        var ws = CopilotMonitor.ParseWorkspace(dir);
        Assert.Equal(("/home/u/app", "org/app", "dev", "Fix login flow", "Fix login flow"), (ws.Cwd, ws.Repository, ws.Branch, ws.Summary, ws.Name));
        Assert.NotNull(ws.CreatedAt);

        File.WriteAllText(Path.Combine(dir, "workspace.yaml"), "summary: auto\nname: My name\nuser_named: true\n");
        Assert.Equal("My name", CopilotMonitor.ParseWorkspace(dir).Summary);
    }

    [Fact]
    public void Copilot_monitor_filesystem_scan_and_traversal_safe_prompts()
    {
        var root = Path.Combine(_dir, "copilot", "session-state");
        WriteJsonl(Path.Combine(root, "s1", "events.jsonl"),
            new { type = "user.message", timestamp = Now(), data = new { content = "Add tests" } },
            new { type = "assistant.message", timestamp = Now(), data = new { content = "Added." } });
        using var monitor = new CopilotMonitor(root);

        var s = Assert.Single(monitor.Scan());
        Assert.Equal("Add tests", s.Summary);
        Assert.False(monitor.DbAvailable);
        Assert.Equal(["Add tests"], monitor.GetPrompts("s1"));
        Assert.Equal(2, monitor.GetTranscript("s1").Count);
        Assert.Empty(monitor.GetPrompts("../s1"));
    }

    [Fact]
    public void Copilot_db_queries_sessions_turns_fts_and_prompts()
    {
        var db = Path.Combine(_dir, "session-store.db");
        using (var c = new SqliteConnection($"Data Source={db}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE sessions (id TEXT, cwd TEXT, repository TEXT, branch TEXT, summary TEXT, updated_at TEXT, created_at TEXT);
                CREATE TABLE turns (session_id TEXT, user_message TEXT, timestamp TEXT);
                CREATE VIRTUAL TABLE search_index USING fts5(session_id, content);
                INSERT INTO sessions VALUES ('s1', '/w/app', 'org/app', 'main', 'Login refactor', datetime('now'), datetime('now','-1 day'));
                INSERT INTO sessions VALUES ('s2', '/w/old', '', 'x', 'Ancient', datetime('now','-90 days'), datetime('now','-90 days'));
                INSERT INTO turns VALUES ('s1', 'refactor the login form', datetime('now','-5 minutes'));
                INSERT INTO turns VALUES ('s1', 'now add tests please', datetime('now'));
                INSERT INTO search_index VALUES ('s1', 'login refactor form tests');
                """;
            cmd.ExecuteNonQuery();
        }

        var store = new CopilotSessionDb(db);
        Assert.True(store.TryOpen());
        var rows = store.QuerySessions()!;
        Assert.Equal("s1", Assert.Single(rows).Id); // older than 30 days filtered
        var stats = store.QueryTurnStats(["s1"])!["s1"];
        Assert.Equal(2, stats.MessageCount);
        Assert.Equal("now add tests please", stats.LatestPrompt);
        Assert.Equal("s1", Assert.Single(store.SearchSessions("logi")!).Id); // prefix match via FTS5
        Assert.Empty(store.SearchSessions("login AND nonexistent")!);
        Assert.Single(store.SearchPrompts("login")!);
        Assert.Single(store.SearchPrompts("tests NOT login")!);
        Assert.Equal(2, store.RecentPrompts()!.Count);
        Assert.Empty(store.SearchPrompts("' OR 1=1 --") ?? []); // parameterized, no injection
    }

    // ── Notifications & filters ──

    private static SessionSummary Session(string status, string id = "s", string provider = "claude-code") =>
        new() { Id = id, Provider = provider, Status = status, Summary = "Refactor auth", Branch = "main", LatestPrompt = "add tests" };

    [Fact]
    public void Notifier_fires_once_on_transition_and_honours_excludes_and_names()
    {
        var shown = new List<(string, string)>();
        var n = new SessionNotifier((t, b) => shown.Add((t, b)));

        Assert.Null(n.OnSessionUpdated(Session(SessionStatus.Thinking)));
        Assert.Equal(("Claude Code - Session Ready", "Refactor auth (main)\n\"add tests\""), n.OnSessionUpdated(Session(SessionStatus.WaitingForUser)));
        Assert.Null(n.OnSessionUpdated(Session(SessionStatus.WaitingForUser))); // no repeat while still waiting

        n.SetNameOverrides(new Dictionary<string, string> { ["c"] = "Pane name" });
        Assert.StartsWith("Pane name", n.OnSessionUpdated(Session(SessionStatus.AwaitingApproval, "c", "copilot"))!.Value.Body);

        n.SetExcludeStrings(["/^copilot/"]);
        Assert.Null(n.OnSessionUpdated(Session(SessionStatus.AwaitingApproval, "d", "copilot") with { Summary = "Other" }));
        n.Enabled = false;
        Assert.Null(n.OnSessionUpdated(Session(SessionStatus.WaitingForUser, "e")));
        Assert.Equal(2, shown.Count);
    }

    [Theory]
    [InlineData("fix the bug [Clawpilot context: Current date is X]", "fix the bug")]
    [InlineData("Here is the conversation:\nuser: old\nassistant: reply\nuser: new ask", "new ask")]
    public void ClawPilot_wrappers_are_stripped(string input, string expected) => Assert.Equal(expected, ClawPilot.StripContext(input));

    [Theory] // tests/unit/shared/and-filter.test.ts semantics
    [InlineData("foo AND bar", "foo bar baz", true)]
    [InlineData("foo AND qux", "foo bar", false)]
    [InlineData("foo NOT bar", "foo bar", false)]
    [InlineData("foo AND -bar", "foo only", true)]
    [InlineData("foo AND -bar", "foo bar", false)]
    [InlineData("", "anything", true)]
    public void And_filter(string query, string haystack, bool expected) =>
        Assert.Equal(expected, AndFilter.MatchesAll(haystack, AndFilter.Tokenize(query)));
}
