using HomeAssistant.Shared;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http;

namespace HomeAssistant.Services.Energy.Tariffs;

/// <summary>
/// The tariff what-if's registrations, in one place so a test can build them (<c>TariffWhatIfServiceTests</c> resolves the service from
/// them): <c>EnergyApp</c> takes <see cref="TariffWhatIfService"/> in its constructor, so a registration that cannot be resolved would stop the
/// battery controller from starting. Needs what the battery services already have registered: <c>ISignalRConnectionService</c>,
/// <c>IAutoPlanService</c>, <c>IEnergyHistoryApiClient</c>, <c>IHaContext</c>, <c>WebSynchronisationConfiguration</c> and <c>TimeProvider</c>.
/// </summary>
public static class TariffWhatIfRegistration
{
    public static IServiceCollection AddTariffWhatIf(this IServiceCollection services)
    {
        services
            .AddHttpClient<ITariffWhatIfApiClient, TariffWhatIfApiClient>((serviceProvider, client) =>
            {
                WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                {
                    client.BaseAddress = new Uri(config.ScheduleApiUrl);
                }
            });

        services
            .AddHttpClient<IOctopusTariffSource, OctopusTariffClient>((httpClient, serviceProvider) => new OctopusTariffClient(httpClient,
                serviceProvider.GetRequiredService<ILogger<OctopusTariffClient>>(), LocalStorageFolder.Resolve(), serviceProvider.GetRequiredService<TimeProvider>()));

        return services.AddScoped<TariffWhatIfService>();
    }
}
