using System.Text.Json.Nodes;
using Tmax.Core.Config;
using Tmax.Core.Kitchen;

namespace Tmax.App.Rpc;

/// <summary>
/// Küchenpass board for the Sessions tab. The renderer calls <c>kitchenBoard:watch</c> (it also renews the polling lease,
/// so call it periodically while the tab is visible; polling lapses on its own afterwards) and receives changes as
/// <c>kitchenBoard:updated</c> events.
/// </summary>
public static class KitchenBoardChannels
{
    public const string Watch = "kitchenBoard:watch";
    public const string Updated = "kitchenBoard:updated";

    private const string ModeKey = "kpassRuntimeMode";
    private const string PathKey = "kpassRuntimePath";

    public static KpassBoardService CreateService(ConfigStore config) =>
        new(() => KpassRuntimeResolver.Resolve(new KpassRuntimeSetting(ConfigString(config, ModeKey), ConfigString(config, PathKey))));

    public static void Register(RpcServer rpc, ConfigStore config, KpassBoardService board, ILogger logger)
    {
        board.Changed += result => rpc.Broadcast(Updated, result);
        config.Changed += (key, _) =>
        {
            if (key is not (ModeKey or PathKey) || !board.IsPolling) return;
            // A different runtime was chosen: show its board right away instead of after the next poll.
            board.RefreshAsync().ContinueWith(
                t => logger.LogDebug(t.Exception, "kpass board refresh after config change failed"),
                TaskContinuationOptions.OnlyOnFaulted);
        };
        rpc.Handle(Watch, async (_, ct) => await board.WatchAsync(ct));
    }

    private static string? ConfigString(ConfigStore config, string key) =>
        config.Get(key) is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
