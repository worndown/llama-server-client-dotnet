using System.Text.Json;

namespace IntegrationTests.Tools;

public sealed class WeatherTool(ToolLedger ledger)
    : LocalTool(
        ledger,
        "weather_info",
        "Return known weather for a date and coordinates obtained from get_datetime and get_location.",
        """{"type":"object","properties":{"date":{"type":"string"},"latitude":{"type":"number"},"longitude":{"type":"number"}},"required":["date","latitude","longitude"],"additionalProperties":false}""")
{
    protected override object Execute(JsonElement arguments)
    {
        Assert.AreEqual(DateTimeTool.Date, arguments.GetProperty("date").GetString());
        Assert.AreEqual(LocationTool.Latitude, arguments.GetProperty("latitude").GetDouble(), 0.00001);
        Assert.AreEqual(LocationTool.Longitude, arguments.GetProperty("longitude").GetDouble(), 0.00001);
        Assert.IsTrue(this.Ledger.Entries.Any(e => e.Name == "get_datetime" && e.Error is null));
        Assert.IsTrue(this.Ledger.Entries.Any(e => e.Name == "get_location" && e.Error is null));
        return new { condition = "snow", temperature_c = -3, advisory = "WEATHER-ORBIT-73" };
    }
}
