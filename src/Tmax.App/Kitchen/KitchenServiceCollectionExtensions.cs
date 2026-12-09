using Tmax.App.Rpc;
using Tmax.Core.AiSessions;
using Tmax.Core.Config;
using Tmax.Core.Kitchen;

namespace Tmax.App.Kitchen;

/// <summary>Service registration for everything the Kitchen integration needs inside the backend.</summary>
public static class KitchenServiceCollectionExtensions
{
    public static IServiceCollection AddKitchenServices(this IServiceCollection services)
    {
        services.AddSingleton<KitchenSessionCatalog>();
        services.AddSingleton<KitchenTerminalRequests>();
        services.AddHostedService<KitchenLiveSessionWatcher>();
        services.AddSingleton(sp => KitchenBoardChannels.CreateService(sp.GetRequiredService<ConfigStore>()));
        services.AddHostedService<KitchenBoardRegistration>();
        return services;
    }

    /// <summary>Wires the Küchenpass board into the RPC server once the backend starts.</summary>
    private sealed class KitchenBoardRegistration(
        RpcServer rpc, ConfigStore config, KpassBoardService board, ILogger<KitchenBoardRegistration> logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            KitchenBoardChannels.Register(rpc, config, board, logger);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
