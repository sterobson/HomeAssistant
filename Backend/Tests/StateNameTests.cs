using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services.Energy;
using Shouldly;
using System;

namespace HomeAssistant.Tests;

/// <summary>The decision history and the log name a battery state in words (HOME-ASSISTANT.md gotcha 52).</summary>
[TestClass]
public sealed class StateNameTests
{
    [TestMethod]
    public void EveryBatteryState_IsRecordedByName_NeverByNumber()
    {
        // 2026-12-03 08:20:36 stored "2" and logged "from 4 to 2" (HOME-ASSISTANT.md gotcha 52).
        foreach (BatteryState state in Enum.GetValues<BatteryState>())
        {
            string name = BatteryControlService.StateName(state);
            name.ShouldBe(state.ToString());
            int.TryParse(name, out _).ShouldBeFalse();
        }

        BatteryControlService.StateName((BatteryState)99).ShouldBe("Unknown(99)");
    }
}
