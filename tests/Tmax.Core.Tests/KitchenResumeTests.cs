using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Tmax.App.Kitchen;
using Tmax.App.Rpc;
using Tmax.Core.AiSessions;
using Tmax.Core.Pty;

namespace Tmax.Core.Tests;

[Collection("Kitchen environment")]
public sealed class KitchenResumeTests
{
    [Theory]
    [InlineData("dev")]
    [InlineData("release")]
    public async Task Resume_uses_the_fixed_launcher_and_exact_session_without_shell_startup_input(string mode)
    {
        var root = Directory.CreateTempSubdirectory("tmax-kitchen-resume-").FullName;
        var oldRoot = Environment.GetEnvironmentVariable("TMAX_KITCHEN_ROOT");
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            var id = Guid.NewGuid().ToString();
            var cwd = Directory.CreateDirectory(Path.Combine(root, "work'tree")).FullName;
            var trusted = Directory.CreateDirectory(Path.Combine(root, "trusted")).FullName;
            Directory.CreateDirectory(Path.Combine(root, "bin"));
            File.WriteAllText(Path.Combine(root, "bin", "kitchen.ps1"), "");
            File.WriteAllText(Path.Combine(trusted, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh"), "");
            Directory.CreateDirectory(Path.Combine(root, "user", "copilot", "session-state", id));
            Environment.SetEnvironmentVariable("TMAX_KITCHEN_ROOT", root);
            Environment.SetEnvironmentVariable("PATH", trusted);
            await using var pty = new PtyManager();
            var requests = new KitchenTerminalRequests(new RpcServer(NullLogger<RpcServer>.Instance), pty,
                (options, profile, _) =>
                {
                    Assert.Equal(cwd, options.Cwd);
                    Assert.True(options.RequireCwd);
                    Assert.Null(options.Env);
                    var command = Encoding.Unicode.GetString(Convert.FromBase64String(profile.Args[^1]));
                    Assert.Contains($"--resume '{id}'", command);
                    Assert.Contains($"kitchen.ps1' {mode} -WorktreePath", command);
                    Assert.Contains("work''tree", command);
                    Assert.DoesNotContain("--session-id", command);
                    Assert.DoesNotContain("ReadLine", command);
                    throw new InvalidOperationException("validated");
                });

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => requests.ResumeAsync(
                new PtyCreateOptions { Id = "pane", Env = new Dictionary<string, string> { ["PATH"] = cwd } },
                new KitchenResume(id, mode, cwd), CancellationToken.None));
            Assert.Equal("validated", error.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMAX_KITCHEN_ROOT", oldRoot);
            Environment.SetEnvironmentVariable("PATH", oldPath);
            TestDirs.Delete(root);
        }
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("missing")]
    [InlineData("running")]
    [InlineData("unknown")]
    public async Task Resume_rejects_invalid_missing_or_already_running_sessions(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("tmax-kitchen-reject-").FullName;
        var oldRoot = Environment.GetEnvironmentVariable("TMAX_KITCHEN_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("TMAX_KITCHEN_ROOT", root);
            var id = scenario == "invalid" ? "../session" : Guid.NewGuid().ToString();
            if (scenario is "running" or "unknown")
            {
                Directory.CreateDirectory(Path.Combine(root, "user", "copilot", "session-state", id));
                var registry = Directory.CreateDirectory(Path.Combine(root, "live-sessions")).FullName;
                if (scenario == "unknown")
                    File.WriteAllText(Path.Combine(registry, id + ".json"), "{");
                else
                {
                    using var process = System.Diagnostics.Process.GetCurrentProcess();
                    File.WriteAllText(Path.Combine(registry, id + ".json"), JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1, provider = "gizmos-kitchen", sessionId = id,
                        launcherProcessId = process.Id, launcherProcessStart = process.StartTime.ToUniversalTime().ToString("O"),
                    }));
                }
            }
            await using var pty = new PtyManager();
            var requests = new KitchenTerminalRequests(new RpcServer(NullLogger<RpcServer>.Instance), pty,
                (_, _, _) => throw new Xunit.Sdk.XunitException("must not spawn"));

            var error = await Record.ExceptionAsync(() => requests.ResumeAsync(new PtyCreateOptions { Id = "pane" },
                new KitchenResume(id, "release", root), CancellationToken.None));

            Assert.NotNull(error);
            Assert.Contains(scenario switch
            {
                "invalid" => "exact Kitchen session UUID",
                "missing" => "not present",
                "unknown" => "Cannot determine whether Kitchen session",
                _ => "already running",
            }, error.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMAX_KITCHEN_ROOT", oldRoot);
            TestDirs.Delete(root);
        }
    }

    [Fact]
    public void Shutdown_captures_six_exact_panes_including_floating_and_background_workspaces()
    {
        JsonObject Terminal(string pane) => new()
        {
            ["terminal"] = new JsonObject { ["paneId"] = pane, ["kitchenResume"] = new JsonObject { ["sessionId"] = "stale" } },
        };
        var panes = Enumerable.Range(1, 6).Select(n => Terminal($"pane-{n}")).ToList();
        var snapshot = new JsonObject
        {
            ["tree"] = panes[0],
            ["floating"] = new JsonArray(panes[1]),
            ["workspaces"] = new JsonArray(new JsonObject
            {
                ["tree"] = new JsonObject { ["kind"] = "split", ["first"] = panes[2], ["second"] = panes[3] },
                ["floating"] = new JsonArray(panes[4], panes[5]),
            }),
            ["savedLayout"] = Terminal("pane-1"),
        };
        var live = Enumerable.Range(1, 5).Select(n => new SessionSummary
        {
            Id = Guid.NewGuid().ToString(), Provider = "copilot", KitchenLive = true, KitchenPaneId = $"pane-{n}",
            KitchenMode = n % 2 == 0 ? "dev" : "release", KitchenWorktreePath = Path.GetTempPath(),
        }).ToList();

        KitchenResume.Capture(snapshot, live);

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(live[i].Id, panes[i]["terminal"]!["kitchenResume"]!["sessionId"]!.GetValue<string>());
            Assert.Equal(live[i].KitchenMode, panes[i]["terminal"]!["kitchenResume"]!["mode"]!.GetValue<string>());
        }
        Assert.Null(panes[5]["terminal"]!["kitchenResume"]);
        Assert.Equal("stale", snapshot["savedLayout"]!["terminal"]!["kitchenResume"]!["sessionId"]!.GetValue<string>());
    }
}
