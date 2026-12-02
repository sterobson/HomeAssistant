using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Health;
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
        BatteryScenarioService batteryScenarioService,
        BatteryHealthService batteryHealthService,
        TariffWhatIfService tariffWhatIfService,
        IGracefulShutdownService shutdownService)
    {
        CancellationToken shutdownToken = shutdownService.ShutdownToken;

        // Answers the battery page's "What if?" panel. It shares this app's AutoPlanService with the battery controller.
        batteryScenarioService.Initialize();

        // Answers the battery page's "Tariff what-if": reads the stored history and Octopus's public rates, and plans in memory.
        tariffWhatIfService.Initialize();

        // Before the battery controller starts, so its first pass already knows any stored event.
        vppEventService.Start();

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
