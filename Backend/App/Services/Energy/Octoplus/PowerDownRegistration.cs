using HomeAssistant.Devices.Batteries;
using Microsoft.Extensions.DependencyInjection;

namespace HomeAssistant.Services.Energy.Octoplus;

public static class PowerDownRegistration
{
    /// <summary>
    /// Octopus Power Downs and weekend Happy Hours: joining and booking them, and the export trim tied to Power Downs (owner, 2026-12-08).
    /// Needs <see cref="SolaxInverter"/> registered.
    /// </summary>
    public static IServiceCollection AddPowerDowns(this IServiceCollection services) =>
        services
            .AddScoped<IExportLimitControl>(provider => provider.GetRequiredService<SolaxInverter>())
            .AddScoped<PowerDownService>()
            .AddScoped<IPowerDownSessions>(provider => provider.GetRequiredService<PowerDownService>())
            .AddScoped<PowerDownExport>()
            .AddScoped<IPowerDownExport>(provider => provider.GetRequiredService<PowerDownExport>())
            .AddScoped<HappyHourBookings>()
            .AddScoped<IHappyHours>(provider => provider.GetRequiredService<HappyHourBookings>())
            .AddScoped<HappyHourService>();
}
