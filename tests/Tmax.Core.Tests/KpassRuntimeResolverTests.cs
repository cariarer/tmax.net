using Tmax.Core.Kitchen;
using Tmax.Core.Platform;

namespace Tmax.Core.Tests;

public sealed class KpassRuntimeResolverTests : IDisposable
{
    private readonly DirectoryInfo _profile = new(Path.Combine(Path.GetTempPath(), "tmax-kpass-" + Guid.NewGuid().ToString("N")));

    public void Dispose() => TestDirs.Delete(_profile.FullName);

    private DirectoryInfo KitchenDir(bool dev = false) =>
        _profile.CreateSubdirectory(Path.Combine("GizmosKitchen", "homes", dev ? "dev-current" : "release", "kuechenpass"));

    private KpassRuntimeResolution Resolve(KpassRuntimeSetting setting) => KpassRuntimeResolver.Resolve(setting, _profile);

    /// <summary>Creates <c>runtime/&lt;version&gt;</c> below the kitchen folder.</summary>
    private static DirectoryInfo Runtime(DirectoryInfo kitchen, string version) =>
        kitchen.CreateSubdirectory(Path.Combine("runtime", version));

    /// <summary>Puts an empty executable into the folder and returns its path.</summary>
    private static string Touch(DirectoryInfo dir)
    {
        dir.Create();
        var path = Path.Combine(dir.FullName, KpassRuntimeResolver.ExecutableName);
        File.WriteAllText(path, "");
        return path;
    }

    private static void WriteConfig(DirectoryInfo kitchen, DirectoryInfo runtime) =>
        File.WriteAllText(Path.Combine(kitchen.FullName, "config.json"),
            System.Text.Json.JsonSerializer.Serialize(new { enabled = true, runtimePath = runtime.FullName }));

    [Fact]
    public void Prefers_the_runtime_named_in_config_over_a_newer_installed_one()
    {
        var kitchen = KitchenDir();
        var configuredDir = Runtime(kitchen, "0.1.0-aaa");
        var configured = Touch(configuredDir);
        Touch(Runtime(kitchen, "0.2.0-bbb"));
        WriteConfig(kitchen, configuredDir);

        Assert.Equal(configured, Resolve(new KpassRuntimeSetting(null)).ExecutablePath);
    }

    [Fact]
    public void Falls_back_to_the_newest_runtime_by_version_when_config_is_stale()
    {
        var kitchen = KitchenDir(dev: true);
        Touch(Runtime(kitchen, "0.9.0-aaa"));
        var newest = Touch(Runtime(kitchen, "0.10.0-bbb"));
        WriteConfig(kitchen, new DirectoryInfo(Path.Combine(kitchen.FullName, "runtime", "gone")));

        Assert.Equal(newest, Resolve(new KpassRuntimeSetting("dev-current")).ExecutablePath);
    }

    [Fact]
    public void Finds_an_executable_nested_below_the_version_folder()
    {
        var nested = Touch(Runtime(KitchenDir(), "1.0.0-x").CreateSubdirectory(Path.Combine("bin", "win-x64")));

        Assert.Equal(nested, Resolve(new KpassRuntimeSetting("release")).ExecutablePath);
    }

    [Fact]
    public void Release_and_dev_current_use_their_own_homes()
    {
        var release = Touch(Runtime(KitchenDir(), "1.0.0-r"));
        var dev = Touch(Runtime(KitchenDir(dev: true), "1.0.0-d"));

        Assert.Equal(release, Resolve(new KpassRuntimeSetting("release")).ExecutablePath);
        Assert.Equal(dev, Resolve(new KpassRuntimeSetting("dev-current")).ExecutablePath);
        Assert.Equal(release, Resolve(new KpassRuntimeSetting("nonsense")).ExecutablePath);
    }

    [Fact]
    public void Reports_a_missing_kitchen_instead_of_throwing()
    {
        var result = Resolve(new KpassRuntimeSetting("release"));

        Assert.Null(result.ExecutablePath);
        Assert.Contains("release", result.Error);
    }

    [Fact]
    public void Custom_path_accepts_an_executable_a_runtime_folder_or_a_kitchen_home()
    {
        var folder = _profile.CreateSubdirectory("custom-exe");
        var exe = Touch(folder);
        var home = _profile.CreateSubdirectory("custom-home");
        var inHome = Touch(Runtime(home.CreateSubdirectory("kuechenpass"), "2.0.0-c"));

        Assert.Equal(exe, Resolve(new KpassRuntimeSetting("custom", exe)).ExecutablePath);
        Assert.Equal(exe, Resolve(new KpassRuntimeSetting("custom", folder.FullName)).ExecutablePath);
        Assert.Equal(inHome, Resolve(new KpassRuntimeSetting("custom", home.FullName)).ExecutablePath);
    }

    [Fact]
    public void Custom_path_expands_a_leading_tilde_to_the_user_profile()
    {
        var exe = Touch(_profile.CreateSubdirectory("tilde"));

        Assert.Equal(exe, Resolve(new KpassRuntimeSetting("custom", "~/tilde")).ExecutablePath);
    }

    [Fact]
    public void Custom_path_without_a_usable_target_is_unavailable()
    {
        foreach (var path in new[] { null, "  ", Path.Combine(_profile.FullName, "does-not-exist") })
        {
            var result = Resolve(new KpassRuntimeSetting("custom", path));

            Assert.Null(result.ExecutablePath);
            Assert.False(string.IsNullOrEmpty(result.Error));
        }
    }
}
