using HomeAssistant;
using HomeAssistant.apps;
using HomeAssistant.apps.Energy;
using HomeAssistant.apps.Energy.Octopus;
using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Services;
using HomeAssistant.Services.Climate;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Health;
using HomeAssistant.Services.Energy.Tariffs;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Services.HouseDevices;
using HomeAssistant.Services.Notifications;
using HomeAssistant.Services.WasteManagement;
using HomeAssistant.Weather;
using HomeAssistant.Weather.WeatherApi;
using HomeAssistantGenerated;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NetDaemon.Extensions.Logging;
using NetDaemon.Extensions.Scheduler;
using NetDaemon.Extensions.Tts;
using NetDaemon.Runtime;
using System.Net.Http;
using System.Reflection;

#pragma warning disable CA1812

try
{
    await Host.CreateDefaultBuilder(args)
        .UseNetDaemonAppSettings()
        .UseNetDaemonDefaultLogging()
        .UseNetDaemonRuntime()
        .UseNetDaemonTextToSpeech()
        .ConfigureAppConfiguration((context, config) =>
        {
            config.AddJsonFile("appsettings.secrets.all.json", optional: true, reloadOnChange: true);
            config.AddJsonFile("appsettings.development.json", optional: true, reloadOnChange: true);
            config.AddJsonFile("appsettings.secrets.development.json", optional: true, reloadOnChange: true);
            config.AddJsonFile("appsettings.production.json", optional: true, reloadOnChange: true);
            config.AddJsonFile("appsettings.secrets.production.json", optional: true, reloadOnChange: true);
        })
        .ConfigureServices((context, services) =>
        {
            services
                .AddAppsFromAssembly(Assembly.GetExecutingAssembly())
                .AddNetDaemonStateManager()
                .AddNetDaemonScheduler()
                .AddHomeAssistantGenerated()
                // Every command the app sends is retried later if Home Assistant answers with an error (HOME-ASSISTANT.md gotcha 24).
                .AddServiceCallRetries()
                .AddSingleton<IGracefulShutdownService, GracefulShutdownService>()
                .AddConfiguration<OctopusConfiguration>(context, "Octopus")
                .AddScoped<OctopusReader>()
                .AddScoped<IHomeAssistantImportRates, HomeAssistantImportRates>()
                .AddScoped<IElectricityRatesReader>(provider => new FallbackElectricityRatesReader(
                    provider.GetRequiredService<OctopusReader>(),
                    provider.GetRequiredService<IHomeAssistantImportRates>(),
                    provider.GetRequiredService<TimeProvider>(),
                    provider.GetRequiredService<ILogger<FallbackElectricityRatesReader>>()))
                .AddScoped<IElectricityMeter, OctopusElectricityMeter>()
                .AddScoped<OctopusElectricityMeter>()
                .AddScoped<SolaxInverter>()
                .AddScoped<IHomeBattery>(provider => provider.GetRequiredService<SolaxInverter>())
                .AddScoped<ISolarPanels>(provider => provider.GetRequiredService<SolaxInverter>())
                .AddScoped<ICarCharger, HypervoltPro3>()
                .AddConfiguration<NotificationConfiguration>(context, "Notifications")
                .AddScoped<NotificationService>()
                .AddConfiguration<WeatherApiConfiguration>(context, "WeatherApi")
                .AddSingleton<IWeatherProvider, WeatherApiProvider>()
                .AddSingleton<LocationProvider>()
                .AddConfiguration<HomeAssistantConfiguration>(context, "HomeAssistantApiEndpoints")
                .AddConfiguration<WebSynchronisationConfiguration>(context, "WebSynchronisation")
                .AddSingleton<HistoryService>()
                .AddConfiguration<YorkBinServiceConfiguration>(context, "YorkBinService")
                .AddSingleton<IWasteCollectionService, YorkWasteCollectionService>()
                .AddScoped<NamedEntities>()
                .AddScoped<INamedEntities>(provider => provider.GetRequiredService<NamedEntities>())
                .AddScoped<IPresenceService, PresenceService>();

            services.AddHttpClient("SignalR", (serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                });

            services.AddSingleton<ISignalRConnectionService>(serviceProvider =>
                {
                    IHttpClientFactory httpClientFactory = serviceProvider.GetRequiredService<IHttpClientFactory>();
                    HttpClient httpClient = httpClientFactory.CreateClient("SignalR");
                    IGracefulShutdownService shutdownService = serviceProvider.GetRequiredService<IGracefulShutdownService>();
                    return new SignalRConnectionService(
                        serviceProvider.GetRequiredService<ILogger<SignalRConnectionService>>(),
                        serviceProvider.GetRequiredService<WebSynchronisationConfiguration>(),
                        httpClient,
                        shutdownService.ShutdownToken);
                });

            services
                .AddHttpClient<IScheduleApiClient, ScheduleApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddScoped<ISchedulePersistenceService, SchedulePersistenceService>()
                .AddScoped<IRoomStatePersistenceService, RoomStatePersistenceService>()
                .AddScoped<IBatteryOverview, BatteryOverview>()
                .AddScoped<IWarmUpRateStore, WarmUpRateStore>()
                .AddScoped<IWarmUpRates, WarmUpRates>()
                .AddScoped<IValveHealthStore, ValveHealthStore>()
                .AddScoped<IValveHealthMonitor, ValveHealthMonitor>()
                .AddScoped<IThermometerReports, ThermometerReports>()
                .AddScoped<HeatingControlService>()
                .AddScoped<BatteryControlService>()
                // Axle Energy VPP events: polled from Axle, kept locally and in the Functions app (owner, 2026-12-01).
                .AddConfiguration<AxleConfiguration>(context, "Axle")
                // One RSA key pair for everything sent to the app in secret (the Axle token, the push send key): exactly one instance.
                .AddSingleton<AppKeyPair>()
                .AddSingleton<IAppDecryptor>(provider => provider.GetRequiredService<AppKeyPair>())
                .AddSingleton<IAxleTokenProvider, AxleTokenStore>()
                .AddHttpClient<IAxleClient, AxleClient>()
                .Services
                .AddHttpClient<IVppEventApiClient, VppEventApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                // Web Push notifications (owner, 2026-12-02): this app decides when, the Functions app sends.
                .AddConfiguration<PushConfiguration>(context, "Push")
                // Each house's push send key is delivered by the Functions app, encrypted to the app's public key (owner, 2026-12-02);
                // Push:SendKey in the config file still wins as an override.
                .AddSingleton<PushKeyStore>()
                .AddSingleton<IPushSendKeyProvider>(provider => provider.GetRequiredService<PushKeyStore>())
                .AddSingleton<PushKeyService>()
                .AddSingleton<IPushKeyRefresher>(provider => provider.GetRequiredService<PushKeyService>())
                .AddHttpClient<IPushKeyApiClient, PushKeyApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddSingleton<INotificationSentStore, NotificationSentStore>()
                .AddSingleton<EpisodeLedger>()
                .AddSingleton<IVppHourLedger, VppHourLedger>()
                .AddSingleton<IDeviceBatteryLevels, DeviceBatteryLevelStore>()
                .AddSingleton<IHeatingFacts, HeatingFacts>()
                .AddScoped<IInverterHealthSource>(provider => provider.GetRequiredService<BatteryControlService>())
                .AddScoped<IPriceHealthSource>(provider => provider.GetRequiredService<BatteryControlService>())
                .AddScoped<PushNotificationService>()
                .AddHttpClient<IPushNotificationApiClient, PushNotificationApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddHttpClient<IBatteryDecisionApiClient, BatteryDecisionApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                // Auto battery zones (owner, 2026-12-01): Open-Meteo sunlight forecast and the half-hourly planner.
                .AddHttpClient<ISunlightForecast, OpenMeteoClient>()
                .Services
                // The forecasts tune themselves from how wrong they have been (owner, 2026-12-02); the planner reads its factors.
                .AddScoped<IForecastTuningStore, ForecastTuningStore>()
                .AddScoped<IForecastTuning, ForecastTuningService>()
                .AddScoped<IAutoPlanService, AutoPlanService>()
                // The battery page's "What if?" panel: re-plans the week with scaled inputs on request (owner, 2026-12-02).
                .AddHttpClient<IBatteryScenarioApiClient, BatteryScenarioApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddScoped<BatteryScenarioService>()
                // The battery page's "Tariff what-if": what a past month would have cost on another Octopus tariff (owner, 2026-12-02).
                .AddTariffWhatIf()
                .AddScoped<VppEventService>()
                .AddScoped<IVppEventSource>(provider => provider.GetRequiredService<VppEventService>())
                .AddHttpClient<IBatteryRulesApiClient, BatteryRulesApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddScoped<IBatteryRulesPersistenceService, BatteryRulesPersistenceService>()
                .AddHttpClient<IEntityPushApiClient, EntityPushApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddHttpClient<IDeviceBatteryApiClient, DeviceBatteryApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddHttpClient<IDeviceSettingsApiClient, DeviceSettingsApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddScoped<IDeviceSettingsPersistenceService, DeviceSettingsPersistenceService>()
                .AddHttpClient<IBatteryPricingApiClient, BatteryPricingApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddHttpClient<IBatteryHistoryApiClient, BatteryHistoryApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddHttpClient<IPowerMonitorApiClient, PowerMonitorApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddHttpClient<IHouseDevicesApiClient, HouseDevicesApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddHttpClient<IEnergyHistoryApiClient, EnergyHistoryApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddHttpClient<IBatteryHealthApiClient, BatteryHealthApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                .AddHttpClient<IAppUpdateApiClient, AppUpdateApiClient>((serviceProvider, client) =>
                {
                    WebSynchronisationConfiguration config = serviceProvider.GetRequiredService<WebSynchronisationConfiguration>();
                    if (!string.IsNullOrEmpty(config.ScheduleApiUrl))
                    {
                        client.BaseAddress = new Uri(config.ScheduleApiUrl);
                    }
                })
                .Services
                // The Supervisor, reached directly from inside the add-on as /addons/self/...: to restart the add-on
                // after an update and to read its watchdog setting. Does nothing outside an add-on.
                .AddHttpClient<IAddonSupervisor, AddonSupervisor>(client => client.BaseAddress = AddonSupervisor.BaseAddress)
                .Services
                .AddSingleton<IAddonRestarter, AddonRestarter>()
                .AddSingleton<IUpdateAttemptLog>(provider => new UpdateAttemptLog(
                    LocalStorageFolder.Resolve(),
                    provider.GetRequiredService<TimeProvider>(),
                    provider.GetRequiredService<ILogger<UpdateAttemptLog>>()))
                .AddScoped<AppUpdateService>()
                .AddScoped<PowerMonitorService>()
                .AddScoped<HouseDevicesService>()
                .AddSingleton<IZigbeeMeshReader, ZigbeeMeshReader>()
                .AddSingleton<EntityPushCoordinator>()
                .AddScoped<EntityPushService>()
                // Scoped, like EntityPushService: it takes IHaContext, which NetDaemon scopes per
                // app, so a singleton cannot be resolved ("Cannot resolve scoped service
                // AppScopedHaContextProvider from root provider"). The "already pushed today" guard
                // still holds: DeviceBatteryApp is built once per app lifetime and keeps this one
                // instance for every scheduled check.
                .AddScoped<DeviceBatteryPushService>()
                .AddScoped<IEnergyRateHistoryReader, EnergyRateHistoryReader>()
                .AddScoped<BatteryHistoryPushService>()
                .AddScoped<BatteryHistoryBackfillService>()
                .AddScoped<EnergyHistoryPushService>()
                .AddScoped<EnergyHistoryBackfillService>()
                .AddScoped<BatteryHealthService>()
                .AddScoped<ElectricityRatePushService>()
                .AddSingleton<TimeProvider>(provider => TimeProvider.System);

        })
        .Build()
        .RunAsync()
        .ConfigureAwait(false);
}
catch (Exception e)
{
    Console.WriteLine($"Failed to start host... {e}");
    throw;
}

internal static class ServiceCollectionExtensions
{
    public static IServiceCollection AddConfiguration<T>(this IServiceCollection services, HostBuilderContext context, string configSection) where T : class, new()
    {
        T config = new();
        context.Configuration.GetSection(configSection).Bind(config);
        return services.AddSingleton<T>(config);
    }
}