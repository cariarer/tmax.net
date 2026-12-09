using Tmax.Core.Kitchen;
using Tmax.Core.Platform;

namespace Tmax.Core.Tests;

public sealed class KpassBoardParserTests
{
    private const string Snapshot = """
    {
      "contract": "kuechenpass.board.snapshot",
      "contractVersion": 1,
      "generatedAt": "2026-12-09T13:00:00Z",
      "futureTopLevelField": { "ignored": true },
      "runtime": { "version": "0.1.0-6eecc4ba3b59", "home": "C:\\Users\\x\\GizmosKitchen\\homes\\dev-current", "environment": "dev" },
      "orders": [
        {
          "id": "order-1", "goal": "verifizierter Draft-PR", "title": null, "status": "active", "environment": "dev",
          "ownerActorId": null, "controllerId": "ctl-1",
          "copilotSessionIds": ["sess-a", "sess-b"], "worktreePaths": ["C:\\repos\\wt"],
          "workItemId": 162945, "unknownOrderField": 42,
          "steps": [
            { "index": 1, "title": "Ziel", "status": "completed", "note": null },
            { "index": 2, "title": "Umsetzen", "status": "needs-decision", "note": "Frage offen" }
          ],
          "activeStep": { "index": 2, "title": "Umsetzen", "status": "needs-decision", "note": "Frage offen" },
          "progress": { "completed": 1, "total": 2 },
          "createdAt": "2026-12-09T10:00:00Z", "updatedAt": "2026-12-09T12:59:00Z"
        },
        { "goal": "no id, cannot be addressed" },
        { "id": "order-2", "status": "completed", "activeStep": null, "copilotSessionIds": [], "worktreePaths": [] }
      ],
      "sessions": [
        { "actorId": "a1", "copilotSessionId": null, "pid": 1234, "cwd": "C:\\repos\\wt", "lastSeenAt": "2026-12-09T12:59:30Z", "orderIds": ["order-1"] }
      ]
    }
    """;

    [Fact]
    public void Parses_a_v1_snapshot_and_ignores_unknown_fields()
    {
        var result = KpassBoardParser.Parse(Snapshot);

        Assert.Equal(KpassBoardStatus.Ok, result.Status);
        Assert.Equal("dev", result.Runtime?.Environment);
        Assert.Equal(["order-1", "order-2"], result.Orders.Select(o => o.Id));

        var order = result.Orders[0];
        Assert.Equal(["sess-a", "sess-b"], order.CopilotSessionIds);
        Assert.Equal(["C:\\repos\\wt"], order.WorktreePaths);
        Assert.Equal("162945", order.WorkItemId);
        Assert.Equal(2, order.Steps.Count);
        Assert.Equal(new KpassStep(2, "Umsetzen", "needs-decision", "Frage offen"), order.ActiveStep);
        Assert.Equal(new KpassProgress(1, 2), order.Progress);
        Assert.Null(result.Orders[1].ActiveStep);
        Assert.Equal(["order-1"], Assert.Single(result.Sessions).OrderIds);
    }

    [Fact]
    public void Rejects_a_different_contract_or_version()
    {
        (string Json, string Hint)[] cases =
        [
            ("""{ "contract": "something.else", "contractVersion": 1 }""", "contract"),
            ("""{ "contract": "kuechenpass.board.snapshot", "contractVersion": 2 }""", "version 2"),
            ("""{ "contract": "kuechenpass.board.snapshot" }""", "version (none)"),
        ];

        foreach (var (json, hint) in cases)
        {
            var result = KpassBoardParser.Parse(json);

            Assert.Equal(KpassBoardStatus.Incompatible, result.Status);
            Assert.Contains(hint, result.Message);
            Assert.Empty(result.Orders);
        }
    }

    [Fact]
    public void Treats_unreadable_output_as_incompatible()
    {
        foreach (var stdout in new[] { "", "   ", "not json", "[1, 2]" })
            Assert.Equal(KpassBoardStatus.Incompatible, KpassBoardParser.Parse(stdout).Status);
    }
}

public sealed class KpassBoardServiceTests
{
    private const string Ok = """{ "contract": "kuechenpass.board.snapshot", "contractVersion": 1, "generatedAt": "{0}", "orders": [ { "id": "o1", "status": "active" } ] }""";

    private static string Snapshot(int generation) => Ok.Replace("{0}", $"t{generation}");

    private static KpassBoardService Service(KpassRunner runner, KpassRuntimeResolution? resolution = null, KpassBoardOptions? options = null) =>
        new(() => resolution ?? KpassRuntimeResolution.Found("kpass-test"), runner, options);

    [Fact]
    public async Task Runs_board_snapshot_without_a_shell_and_returns_the_parsed_board()
    {
        string[]? seen = null;
        using var service = Service((exe, args, _, _) => { seen = [exe, .. args]; return Task.FromResult(Snapshot(1)); });

        var result = await service.RefreshAsync();

        Assert.Equal(["kpass-test", "board", "snapshot"], seen!);
        Assert.Equal(KpassBoardStatus.Ok, result.Status);
        Assert.Equal("o1", Assert.Single(result.Orders).Id);
    }

    [Fact]
    public async Task A_missing_runtime_is_unavailable_and_never_starts_a_process()
    {
        var started = false;
        using var service = Service((_, _, _, _) => { started = true; return Task.FromResult(""); },
            KpassRuntimeResolution.Missing("no kitchen here"));

        var result = await service.RefreshAsync();

        Assert.False(started);
        Assert.Equal(KpassBoardStatus.Unavailable, result.Status);
        Assert.Equal("no kitchen here", result.Message);
    }

    [Fact]
    public async Task A_kpass_without_the_command_is_unavailable_with_its_first_stderr_line()
    {
        using var service = Service((_, _, _, _) =>
            throw new ProcessFailedException("failed", 2, "Unknown command 'board'\nUsage: kpass ..."));

        var result = await service.RefreshAsync();

        Assert.Equal(KpassBoardStatus.Unavailable, result.Status);
        Assert.Contains("exit 2", result.Message);
        Assert.Contains("Unknown command 'board'", result.Message);
        Assert.DoesNotContain("Usage", result.Message);
    }

    [Fact]
    public async Task Timeouts_and_start_failures_are_unavailable()
    {
        using var timedOut = Service((_, _, _, _) => throw new TimeoutException());
        using var cannotStart = Service((_, _, _, _) => throw new System.ComponentModel.Win32Exception("access denied"));

        Assert.Contains("timed out", (await timedOut.RefreshAsync()).Message);
        Assert.Contains("access denied", (await cannotStart.RefreshAsync()).Message);
    }

    [Fact]
    public async Task An_incompatible_contract_is_reported_as_such()
    {
        using var service = Service((_, _, _, _) =>
            Task.FromResult("""{ "contract": "kuechenpass.board.snapshot", "contractVersion": 9 }"""));

        Assert.Equal(KpassBoardStatus.Incompatible, (await service.RefreshAsync()).Status);
    }

    [Fact]
    public async Task Changed_fires_only_when_the_board_content_differs_not_for_a_new_generation_time()
    {
        var snapshots = new Queue<string>(
        [
            Snapshot(1), Snapshot(2),
            Snapshot(2).Replace("active", "blocked"),
        ]);
        using var service = Service((_, _, _, _) => Task.FromResult(snapshots.Dequeue()));
        var changes = new List<string?>();
        service.Changed += r => changes.Add(r.Orders.Single().Status);

        await service.RefreshAsync();
        await service.RefreshAsync();
        await service.RefreshAsync();

        Assert.Equal(["active", "blocked"], changes);
    }

    [Fact]
    public async Task Polls_while_watched_and_stops_after_unwatch()
    {
        var calls = 0;
        var enoughCalls = new TaskCompletionSource();
        var options = new KpassBoardOptions { PollInterval = TimeSpan.FromMilliseconds(10), Lease = TimeSpan.FromSeconds(30) };
        using var service = Service((_, _, _, _) =>
        {
            if (Interlocked.Increment(ref calls) >= 4) enoughCalls.TrySetResult();
            return Task.FromResult(Snapshot(0));
        }, options: options);

        await service.WatchAsync();
        await enoughCalls.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(service.IsPolling);

        service.Unwatch();
        await WaitUntil(() => !service.IsPolling);
        var settled = Volatile.Read(ref calls);
        await Task.Delay(100);

        Assert.Equal(settled, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Polling_stops_by_itself_when_the_lease_lapses()
    {
        var options = new KpassBoardOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10), Lease = TimeSpan.FromMilliseconds(50),
        };
        using var service = Service((_, _, _, _) => Task.FromResult(Snapshot(0)), options: options);

        await service.WatchAsync();

        await WaitUntil(() => !service.IsPolling);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition was not met in time");
            await Task.Delay(10);
        }
    }
}
