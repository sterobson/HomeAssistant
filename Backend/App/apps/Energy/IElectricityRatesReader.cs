using System.Collections.Generic;
using System.Threading.Tasks;

namespace HomeAssistant.apps.Energy;

public interface IElectricityRatesReader
{
    public Task<EnergyRate> GetCurrentElectricityImportRateAsync();

    public Task<List<EnergyRate>> GetElectricityImportRatesAsync(DateTime from, DateTime to);

    /// <summary>
    /// The import rates Home Assistant's Octopus integration has worked out, which unlike the published ones know about
    /// Intelligent Octopus Go's smart-charge dispatches (a dispatch's half hours are priced cheap). Used to tell how long
    /// a rate the live sensor has just switched to will last. Empty when there are none, which is what a reader that
    /// does not know them returns.
    /// </summary>
    public Task<List<EnergyRate>> GetDispatchAwareImportRatesAsync(DateTime from, DateTime to) => Task.FromResult(new List<EnergyRate>());

    public Task<EnergyRate> GetCurrentElectricityExportRateAsync();

    public Task<List<EnergyRate>> GetElectricityExportRatesAsync(DateTime from, DateTime to);
}
