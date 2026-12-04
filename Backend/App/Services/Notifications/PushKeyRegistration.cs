using HomeAssistant.Services.Energy.Vpp;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http;

namespace HomeAssistant.Services.Notifications;

/// <summary>
/// The registrations for the app's RSA key pair, the Axle token store that shares it, and this house's push send key and the
/// client that sends with it. One place so a test can resolve them (<c>PushKeyTests</c>): <c>EnergyApp</c> takes
/// <see cref="PushKeyService"/> in its constructor and the Axle token store feeds <c>VppEventService</c>, so one that could not be
/// resolved would stop the battery controller starting. The caller registers <c>AxleConfiguration</c>, <c>PushConfiguration</c>,
/// <c>WebSynchronisationConfiguration</c>, the SignalR connection, <c>TimeProvider</c> and the shutdown service.
/// </summary>
public static class PushKeyRegistration
{
    public static IServiceCollection AddPushKeys(this IServiceCollection services)
    {
        // One RSA key pair for everything sent to the app in secret (the Axle token, the push send key): exactly one instance.
        services.AddSingleton<AppKeyPair>();
        services.AddSingleton<IAppDecryptor>(provider => provider.GetRequiredService<AppKeyPair>());
        services.AddSingleton<IAxleTokenProvider, AxleTokenStore>();

        // Each house's push send key is delivered by the Functions app, encrypted to the app's public key (owner, 2026-12-02);
        // Push:SendKey in the config file still wins as an override.
        services.AddSingleton<PushKeyStore>();
        services.AddSingleton<IPushSendKeyProvider>(provider => provider.GetRequiredService<PushKeyStore>());
        // A singleton on purpose (it starts once and lives as long as the process), so it must hold the process-wide SignalR
        // connection and shutdown service, not the per-app-instance ones that are registered under the interfaces
        // (HOME-ASSISTANT.md gotcha 58): the per-instance ones would be taken off when the instance that first asked is unloaded.
        // The app registers the concrete process-wide classes; a test that registers only the interfaces gets those.
        services.AddSingleton<PushKeyService>(provider => new PushKeyService(
            provider.GetRequiredService<IPushKeyApiClient>(),
            provider.GetRequiredService<IAppDecryptor>(),
            provider.GetRequiredService<PushKeyStore>(),
            (ISignalRConnectionService?)provider.GetService<SignalRConnectionService>() ?? provider.GetService<ISignalRConnectionService>(),
            provider.GetRequiredService<WebSynchronisationConfiguration>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<PushKeyService>>(),
            (IGracefulShutdownService?)provider.GetService<GracefulShutdownService>() ?? provider.GetRequiredService<IGracefulShutdownService>()));
        services.AddSingleton<IPushKeyRefresher>(provider => provider.GetRequiredService<PushKeyService>());

        services.AddHttpClient<IPushKeyApiClient, PushKeyApiClient>(ConfigureBaseAddress);
        services.AddHttpClient<IPushNotificationApiClient, PushNotificationApiClient>(ConfigureBaseAddress);
        return services;
    }

    private static void ConfigureBaseAddress(IServiceProvider serviceProvider, HttpClient client)
    {
        WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
        if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
        {
            client.BaseAddress = new Uri(config.ScheduleApiUrl);
        }
    }
}
