using HomeAssistant.Devices.Batteries;
using Microsoft.Extensions.DependencyInjection;

namespace HomeAssistant.Services.Energy.Octoplus;

public static class PowerDownRegistration
{
    /// <summary>
    /// Octopus Power Downs and weekend Happy Hours: joining and booking them, and the export trim tied to Power Downs (owner, 2026-12-08).
    /// </summary>
    public static IServiceCollection AddPowerDowns(this IServiceCollection services) =>
        services
            .AddScoped<IRemoteExport, SolaxRemoteExport>()
            .AddScoped<PowerDownService>()
            .AddScoped<IPowerDownSessions>(provider => provider.GetRequiredService<PowerDownService>())
            .AddScoped<IPowerDownBaselines, PowerDownBaselines>()
            .AddScoped<PowerDownExport>()
            .AddScoped<IPowerDownExport>(provider => provider.GetRequiredService<PowerDownExport>())
            .AddScoped<HappyHourBookings>()
            .AddScoped<IHappyHours>(provider => provider.GetRequiredService<HappyHourBookings>())
            .AddScoped<HappyHourService>();
}
