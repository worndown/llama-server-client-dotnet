namespace IntegrationTests.Tools;

public sealed class LocationTool(ToolLedger ledger) 
    : LocalTool(ledger, "get_location", "Return the fixed user's location.", """{"type":"object","properties":{},"additionalProperties":false}""")
{
    public const double Latitude = 45.5231;
    public const double Longitude = -122.6765;
    protected override object Execute(System.Text.Json.JsonElement arguments) => new { city = "Portland", region = "Oregon", country = "United States", latitude = Latitude, longitude = Longitude };
}
