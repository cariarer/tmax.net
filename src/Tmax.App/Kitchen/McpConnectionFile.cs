using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace Tmax.App.Kitchen;

public sealed class McpConnectionFile : IDisposable
{
    private bool _published;

    public McpConnectionFile(string dataDir)
    {
        var instanceId = Guid.NewGuid().ToString("N");
        Path = System.IO.Path.Combine(System.IO.Path.GetFullPath(dataDir), "mcp", $"{instanceId}.json");
    }

    public string Path { get; }

    public void Publish(string url, string token)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var temporary = Path + ".tmp";
        var content = JsonSerializer.SerializeToUtf8Bytes(new
        {
            pid = Environment.ProcessId,
            startedAt = DateTimeOffset.UtcNow,
            mcpServers = new Dictionary<string, object>
            {
                ["tmax"] = new { type = "http", url, headers = new { Authorization = $"Bearer {token}" } },
            },
        });
        try
        {
            using (var stream = CreatePrivate(temporary))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, Path);
            _published = true;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static FileStream CreatePrivate(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new InvalidOperationException("Current user identity is unavailable.");
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(user);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096,
                FileOptions.None, security);
        }
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }

    public void Dispose()
    {
        if (_published) File.Delete(Path);
    }
}
