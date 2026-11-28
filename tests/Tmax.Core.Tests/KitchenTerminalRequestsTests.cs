using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Tmax.App.Kitchen;
using Tmax.App.Rpc;
using Tmax.Core.Pty;

namespace Tmax.Core.Tests;

[CollectionDefinition("Kitchen environment", DisableParallelization = true)]
public sealed class KitchenEnvironmentCollection { }

[Collection("Kitchen environment")]
public class KitchenTerminalRequestsTests
{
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
            Assert.True(requests.IsKitchenStartPending(paneId));
            var write = await InvokeAsync(clientSocket, 2, "pty:write", paneId, "\r");
            Assert.Contains("not ready", write.GetProperty("error").GetString());
            Assert.Equal(0, pty.Get(paneId)!.Stats.WriteCount);

            gate.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => creating);
            Assert.False(requests.IsKitchenStartPending(paneId));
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
