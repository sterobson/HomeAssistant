using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Health;
using HomeAssistant.Services.Energy.Octoplus;
using HomeAssistant.Services.Energy.Tariffs;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Services.Notifications;
using System.Reactive.Concurrency;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.apps.HassModel.Energy;

[NetDaemonApp]
internal class EnergyApp
{
    public EnergyApp(
        IScheduler scheduler,
        BatteryControlService batteryControlService,
        BatteryHistoryPushService batteryHistoryPushService,
        BatteryHistoryBackfillService batteryHistoryBackfillService,
        EnergyHistoryPushService energyHistoryPushService,
        EnergyHistoryBackfillService energyHistoryBackfillService,
        ElectricityRatePushService electricityRatePushService,
        EntityPushService entityPushService,
        PowerMonitorService powerMonitorService,
        VppEventService vppEventService,
        PushNotificationService pushNotificationService,
        PushKeyService pushKeyService,
        BatteryScenarioService batteryScenarioService,
        BatteryHealthService batteryHealthService,
        TariffWhatIfService tariffWhatIfService,
        PowerDownService powerDownService,
        PowerDownExport powerDownExport,
        HappyHourService happyHourService,
        IGracefulShutdownService shutdownService)
    {
        CancellationToken shutdownToken = shutdownService.ShutdownToken;

        // Answers the battery page's "What if?" panel. It shares this app's AutoPlanService with the battery controller.
        batteryScenarioService.Initialize();

        // Answers the battery page's "Tariff what-if": reads the stored history and Octopus's public rates, and plans in memory.
        tariffWhatIfService.Initialize();

        // Before the battery controller starts, so its first pass already knows any stored event.
        vppEventService.Start();

        // Joins Octopus Power Downs, and puts back at once any export trim an earlier run left on the inverter.
        powerDownExport.Start();
        powerDownService.Start();

        // Books Octoplus weekend Happy Hours when there are tokens for one.
        happyHourService.Start();

        // Fetches this house's push send key from the Functions app, now and whenever it announces one (it does once this
        // app has reported its public key, which VppEventService's first poll does).
        pushKeyService.Start();

        Task.Delay(1000, shutdownToken).ContinueWith(value => batteryControlService.Start(),
            TaskContinuationOptions.NotOnCanceled);

        // Web Push notifications: decides from the projection and the VPP events, so after both are running.
        Task.Delay(TimeSpan.FromSeconds(30), shutdownToken).ContinueWith(_ => pushNotificationService.Start(),
            TaskContinuationOptions.NotOnCanceled);

        batteryHistoryPushService.Initialize();
        batteryHistoryBackfillService.Initialize();
        energyHistoryPushService.Initialize();
        energyHistoryBackfillService.Initialize();
        electricityRatePushService.Initialize();
        batteryHealthService.Initialize();
        powerMonitorService.Initialize();

        Task.Delay(TimeSpan.FromSeconds(30), shutdownToken).ContinueWith(async _ =>
            await entityPushService.PushEntitiesIfDueAsync(),
            TaskContinuationOptions.NotOnCanceled);

        scheduler.SchedulePeriodic(TimeSpan.FromHours(6), async () =>
        {
            if (shutdownToken.IsCancellationRequested) return;
            await entityPushService.PushEntitiesIfDueAsync();
        });
    }
}
