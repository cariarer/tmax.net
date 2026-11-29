using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Tmax.App.Kitchen;
using Tmax.App.Rpc;
using Tmax.Core.Platform;
using Tmax.Core.Pty;

namespace Tmax.Core.Tests;

[CollectionDefinition("Kitchen environment", DisableParallelization = true)]
public sealed class KitchenEnvironmentCollection { }

[Collection("Kitchen environment")]
public class KitchenTerminalRequestsTests
{
    [Theory]
    [InlineData("worktree")]
    [InlineData("launch-subdirectory")]
    [InlineData("launch-root")]
    public async Task Kitchen_start_does_not_run_git_from_untrusted_directories(string location)
    {
        var root = Directory.CreateTempSubdirectory("tmax-untrusted-git-").FullName;
        var worktree = Directory.CreateDirectory(Path.Combine(root, "worktree")).FullName;
        var launch = Directory.CreateDirectory(Path.Combine(root, "launch")).FullName;
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        var oldCwd = Environment.CurrentDirectory;
        try
        {
            await ProcessRunner.RunAsync("git", ["init", "--quiet"], worktree);
            var candidateDir = location == "launch-subdirectory"
                ? Directory.CreateDirectory(Path.Combine(launch, "bin")).FullName : worktree;
            var candidate = Path.Combine(candidateDir, OperatingSystem.IsWindows() ? "git.exe" : "git");
            await File.WriteAllTextAsync(candidate, "#!/bin/sh\nprintf '/not-the-repository\\n'\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(candidate, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.CurrentDirectory = location == "launch-root" ? Path.GetPathRoot(launch)! : launch;
            Environment.SetEnvironmentVariable("PATH", candidateDir + Path.PathSeparator + oldPath);
            await using var pty = new PtyManager();
            var requests = new KitchenTerminalRequests(new RpcServer(NullLogger<RpcServer>.Instance), pty);

            var error = await Assert.ThrowsAsync<McpException>(() => KitchenMcpTools.KitchenStart(requests, worktree));

            Assert.Contains("No tmax window", error.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Environment.CurrentDirectory = oldCwd;
            TestDirs.Delete(root);
        }
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("requested")]
    [InlineData("unreported")]
    [InlineData("early")]
    [InlineData("raw-percent")]
    [InlineData("ambiguous-uri")]
    [InlineData("root")]
    [InlineData("native-profile")]
    [InlineData("symlink")]
    [InlineData("foreign-unc")]
    public async Task Open_terminal_requires_a_shell_report_of_the_requested_directory(string scenario)
    {
        if (scenario == "symlink" && OperatingSystem.IsWindows()) return;
        if (scenario == "foreign-unc" && !OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("tmax-terminal-cwd-").FullName;
        var target = scenario == "symlink" ? Directory.CreateDirectory(Path.Combine(root, "target")).FullName : null;
        var requested = scenario == "root" ? Path.GetPathRoot(root)! : scenario == "symlink"
            ? Directory.CreateSymbolicLink(Path.Combine(root, "alias"), target!).FullName :
            Directory.CreateDirectory(Path.Combine(root, scenario == "raw-percent" ? "requested X" :
                scenario == "ambiguous-uri" ? "requested%20X" : "requested%20 &")).FullName;
        var actual = scenario == "symlink" ? target! : scenario is "changed" or "early" or "raw-percent" or "ambiguous-uri"
            ? Directory.CreateDirectory(Path.Combine(root, scenario == "raw-percent" ? "requested%20X" :
                scenario == "ambiguous-uri" ? "requested X" : "actual")).FullName
            : requested;
        try
        {
            var psReport = scenario == "unreported" ? "" : scenario == "foreign-unc" ?
                "function prompt { [Console]::Write(([char]27).ToString() + ']9;9;\\\\tmax-foreign.invalid\\share' + [char]7 + [char]27 + ']133;A' + [char]7); 'PS> ' }" :
                scenario == "ambiguous-uri" ?
                "function prompt { [Console]::Write(([char]27).ToString() + ']7;' + [Uri]::new((Get-Location).Path).AbsoluteUri + [char]7 + [char]27 + ']133;A' + [char]7); 'PS> ' }" :
                "function prompt { [Console]::Write(([char]27).ToString() + ']9;'); Start-Sleep -Milliseconds 100; " +
                "[Console]::Write('9;' + (Get-Location).Path + [char]7 + [char]27 + ']133;A' + [char]7); 'PS> ' }";
            var psEarly = scenario == "early"
                ? $"Set-Location -LiteralPath '{requested.Replace("'", "''")}'; [Console]::Write(([char]27).ToString() + ']9;9;' + (Get-Location).Path + [char]7); Start-Sleep -Milliseconds 500; "
                : "";
            var shReport = scenario == "unreported" ? "unset PROMPT_COMMAND;" : scenario == "ambiguous-uri" ?
                "export PROMPT_COMMAND='printf \"\\033]7;file://%s\\007\\033]133;A\\007\" \"${PWD// /%20}\"';" :
                "export PROMPT_COMMAND='printf \"\\033]7;file://%s\\007\\033]133;A\\007\" \"$PWD\"';";
            var shEarly = scenario == "early"
                ? $"cd '{requested.Replace("'", "'\\''")}'; printf '\\033]7;file://%s\\007' \"$PWD\"; sleep 0.5; "
                : "";
            var shell = scenario == "native-profile"
                ? (OperatingSystem.IsWindows()
                    ? new ShellProfile("powershell", "powershell",
                        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), ["-NoLogo", "-NoProfile"])
                    : OperatingSystem.IsMacOS()
                    ? new ShellProfile("zsh", "zsh", "/bin/zsh", ["-f"])
                    : new ShellProfile("bash", "bash", "/bin/bash", ["--noprofile", "--norc", "-i"]))
                : OperatingSystem.IsWindows()
                ? new ShellProfile("powershell", "powershell",
                    Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                    ["-NoLogo", "-NoProfile", "-NoExit", "-Command",
                        $"{psEarly}Set-Location -LiteralPath '{actual.Replace("'", "''")}'; {psReport}"])
                : new ShellProfile("bash", "bash", "/bin/bash",
                    ["-c", $"{shEarly}cd '{actual.Replace("'", "'\\''")}'; {shReport} exec /bin/bash --noprofile --norc -i"]);
            await using var pty = new PtyManager([shell]);
            var rpc = new RpcServer(NullLogger<RpcServer>.Instance);
            var requests = new KitchenTerminalRequests(rpc, pty);
            PtyChannels.Register(rpc, pty, requests);

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var client = new TcpClient();
            var connecting = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var server = await listener.AcceptTcpClientAsync();
            await connecting;
            using var clientSocket = WebSocket.CreateFromStream(client.GetStream(), false, null, TimeSpan.FromSeconds(30));
            using var serverSocket = WebSocket.CreateFromStream(server.GetStream(), true, null, TimeSpan.FromSeconds(30));
            using var cancel = new CancellationTokenSource();
            var connection = rpc.RunConnectionAsync(serverSocket, cancel.Token);

            var opening = requests.OpenAsync(requested, null, CancellationToken.None);
            var opened = await ReceiveAsync(clientSocket, message => message.GetProperty("type").GetString() == "event");
            var requestId = opened.GetProperty("args")[0].GetString()!;
            var claim = await InvokeAsync(clientSocket, 1, "kitchen:claimTerminal", requestId);
            var paneId = claim.GetProperty("result").GetProperty("paneId").GetString()!;
            var token = claim.GetProperty("result").GetProperty("claimToken").GetString()!;
            var info = await pty.CreateAsync(new PtyCreateOptions { Id = paneId, Cwd = requested, RequireCwd = true });
            using var shellProcess = Process.GetProcessById(info.Pid);
            var earlyWrite = await InvokeAsync(clientSocket, 2, "pty:write", paneId, "\r");
            Assert.Contains("not ready", earlyWrite.GetProperty("error").GetString());
            await InvokeAsync(clientSocket, 3, "kitchen:completeTerminal", requestId, token);

            if (scenario is "requested" or "root" or "native-profile" or "symlink")
                Assert.Equal(paneId, await opening);
            else
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => opening);
                Assert.Contains(scenario == "foreign-unc" ? "another host" : "working directory", error.Message, StringComparison.OrdinalIgnoreCase);
            }
            await cancel.CancelAsync();
            await connection;
            await pty.Get(paneId)!.DisposeAsync();
            await shellProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            TestDirs.Delete(root);
        }
    }

    [Fact]
    public async Task Kitchen_start_skips_pwsh_reached_through_a_path_alias_into_the_worktree()
    {
        var root = Directory.CreateTempSubdirectory("tmax-kitchen-alias-").FullName;
        var exe = OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";
        var worktree = Directory.CreateDirectory(Path.Combine(root, "worktree")).FullName;
        var worktreeBin = Directory.CreateDirectory(Path.Combine(worktree, "bin")).FullName;
        var trusted = Directory.CreateDirectory(Path.Combine(root, "trusted")).FullName;
        var alias = Path.Combine(root, "alias");
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        File.WriteAllText(Path.Combine(root, "bin", "kitchen.ps1"), "");
        File.WriteAllText(Path.Combine(worktreeBin, exe), "");
        File.WriteAllText(Path.Combine(trusted, exe), "");
        if (OperatingSystem.IsWindows())
            await ProcessRunner.RunAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "mklink", "/J", alias, worktreeBin], root);
        else
            Directory.CreateSymbolicLink(alias, worktreeBin);
        var oldRoot = Environment.GetEnvironmentVariable("TMAX_KITCHEN_ROOT");
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        var selected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var pty = new PtyManager();
            var rpc = new RpcServer(NullLogger<RpcServer>.Instance);
            var requests = new KitchenTerminalRequests(rpc, pty, (_, profile, _) =>
            {
                selected.TrySetResult(profile.Path);
                throw new InvalidOperationException("stop");
            });

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var client = new TcpClient();
            var connecting = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var server = await listener.AcceptTcpClientAsync();
            await connecting;
            using var clientSocket = WebSocket.CreateFromStream(client.GetStream(), false, null, TimeSpan.FromSeconds(30));
            using var serverSocket = WebSocket.CreateFromStream(server.GetStream(), true, null, TimeSpan.FromSeconds(30));
            using var cancel = new CancellationTokenSource();
            var connection = rpc.RunConnectionAsync(serverSocket, cancel.Token);

            Environment.SetEnvironmentVariable("TMAX_KITCHEN_ROOT", root);
            Environment.SetEnvironmentVariable("PATH", alias + Path.PathSeparator + trusted + Path.PathSeparator + oldPath);
            Task<string> opening;
            try { opening = requests.OpenAsync(worktree, "auto", cancel.Token); }
            finally
            {
                Environment.SetEnvironmentVariable("TMAX_KITCHEN_ROOT", oldRoot);
                Environment.SetEnvironmentVariable("PATH", oldPath);
            }

            var opened = await ReceiveAsync(clientSocket, message => message.GetProperty("type").GetString() == "event");
            var claim = await InvokeAsync(clientSocket, 1, "kitchen:claimTerminal", opened.GetProperty("args")[0].GetString()!);
            var paneId = claim.GetProperty("result").GetProperty("paneId").GetString()!;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                requests.CreateKitchenPtyAsync(new PtyCreateOptions { Id = paneId, Cwd = worktree }, CancellationToken.None));

            Assert.Equal(Path.Combine(trusted, exe), await selected.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
            await connection;
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMAX_KITCHEN_ROOT", oldRoot);
            Environment.SetEnvironmentVariable("PATH", oldPath);
            if (OperatingSystem.IsWindows()) Directory.Delete(alias);
            TestDirs.Delete(root);
        }
    }

    [Fact]
    public async Task Timed_out_spawn_rejects_input_until_the_late_terminal_is_closed()
    {
        var root = Directory.CreateTempSubdirectory("tmax-kitchen-race-").FullName;
        var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
        var worktree = Directory.CreateDirectory(Path.Combine(root, "worktree")).FullName;
        File.WriteAllText(Path.Combine(bin, "kitchen.ps1"), "");
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh"), "");
        var oldRoot = Environment.GetEnvironmentVariable("TMAX_KITCHEN_ROOT");
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var shell = OperatingSystem.IsWindows()
                ? new ShellProfile("cmd", "cmd", Path.Combine(Environment.SystemDirectory, "cmd.exe"), [])
                : new ShellProfile("sh", "sh", "/bin/sh", []);
            await using var pty = new PtyManager([shell]);
            var rpc = new RpcServer(NullLogger<RpcServer>.Instance);
            var requests = new KitchenTerminalRequests(rpc, pty, async (options, profile, ct) =>
            {
                Assert.Equal(Path.Combine(bin, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh"), profile.Path);
                var info = await pty.CreateAsync(options, ct);
                registered.TrySetResult();
                await gate.Task;
                return info;
            });
            PtyChannels.Register(rpc, pty, requests);

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var client = new TcpClient();
            var connecting = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var server = await listener.AcceptTcpClientAsync();
            await connecting;
            using var clientSocket = WebSocket.CreateFromStream(client.GetStream(), false, null, TimeSpan.FromSeconds(30));
            using var serverSocket = WebSocket.CreateFromStream(server.GetStream(), true, null, TimeSpan.FromSeconds(30));
            using var cancel = new CancellationTokenSource();
            var connection = rpc.RunConnectionAsync(serverSocket, cancel.Token);

            Environment.SetEnvironmentVariable("TMAX_KITCHEN_ROOT", root);
            Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + oldPath);
            Task<string> opening;
            try { opening = requests.OpenAsync(worktree, "auto", CancellationToken.None); }
            finally
            {
                Environment.SetEnvironmentVariable("TMAX_KITCHEN_ROOT", oldRoot);
                Environment.SetEnvironmentVariable("PATH", oldPath);
            }

            var opened = await ReceiveAsync(clientSocket, message => message.GetProperty("type").GetString() == "event");
            var requestId = opened.GetProperty("args")[0].GetString()!;
            var claim = await InvokeAsync(clientSocket, 1, "kitchen:claimTerminal", requestId);
            var paneId = claim.GetProperty("result").GetProperty("paneId").GetString()!;
            var creating = requests.CreateKitchenPtyAsync(new PtyCreateOptions { Id = paneId, Cwd = worktree }, CancellationToken.None);
            await registered.Task.WaitAsync(TimeSpan.FromSeconds(15));

            await Assert.ThrowsAsync<InvalidOperationException>(() => opening);
            Assert.True(requests.IsTerminalStartPending(paneId));
            var write = await InvokeAsync(clientSocket, 2, "pty:write", paneId, "\r");
            Assert.Contains("not ready", write.GetProperty("error").GetString());
            Assert.Equal(0, pty.Get(paneId)!.Stats.WriteCount);

            gate.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => creating);
            Assert.False(requests.IsTerminalStartPending(paneId));
            Assert.Null(pty.Get(paneId));

            await pty.CreateAsync(new PtyCreateOptions { Id = paneId, Cwd = worktree });
            var ordinaryWrite = await InvokeAsync(clientSocket, 3, "pty:write", paneId, "\r");
            Assert.False(ordinaryWrite.TryGetProperty("error", out _));
            Assert.Equal(1, pty.Get(paneId)!.Stats.WriteCount);
            await cancel.CancelAsync();
            await connection;
        }
        finally
        {
            gate.TrySetResult();
            Environment.SetEnvironmentVariable("TMAX_KITCHEN_ROOT", oldRoot);
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<JsonElement> InvokeAsync(WebSocket socket, int id, string channel, params object[] args)
    {
        var json = JsonSerializer.Serialize(new { type = "invoke", id, channel, args });
        await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
        return await ReceiveAsync(socket, message =>
            message.GetProperty("type").GetString() == "reply" && message.GetProperty("id").GetInt32() == id);
    }

    private static async Task<JsonElement> ReceiveAsync(WebSocket socket, Func<JsonElement, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var buffer = new byte[65536];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);
            using var document = JsonDocument.Parse(message.ToArray());
            if (predicate(document.RootElement)) return document.RootElement.Clone();
        }
    }
}
