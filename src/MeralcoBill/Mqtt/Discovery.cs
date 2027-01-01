using System.Text.Json.Nodes;

namespace MeralcoBill.Mqtt;

/// <summary>The entities, as Home Assistant MQTT discovery payloads.</summary>
public static class Discovery
{
    private const string Money = "PHP";
    private const string Diagnostic = "diagnostic";

    private sealed record Sensor(string Key, string Name, string? Unit = null, string? DeviceClass = null, string? StateClass = null,
        string? Icon = null, string? Category = null, int? Precision = null, string? LastReset = null, string? Attributes = null, bool Midnight = false);

    private static readonly Sensor[] Sensors =
    [
        new("amount_due", "Amount due", Money, "monetary", Precision: 2),
        new("last_payment", "Last payment", Money, "monetary", Precision: 2, Icon: "mdi:cash-check"),
        new("last_payment_date", "Last payment date", DeviceClass: "date", Icon: "mdi:calendar-check"),
        // Timestamps (midnight in Manila), because time triggers accept those and not date sensors.
        new("due_date", "Due date", DeviceClass: "timestamp", Icon: "mdi:calendar-alert", Midnight: true),
        new("bill_amount", "Bill amount", Money, "monetary", Precision: 2, Icon: "mdi:receipt-text"),
        new("electricity_cost", "Electricity cost", Money, "monetary", "total", Precision: 2, LastReset: "period_start", Attributes: "charges"),
        new("applied_credits", "Applied credits", Money, "monetary", Precision: 2),
        new("consumption", "Consumption", "kWh", "energy", "total", LastReset: "period_start", Attributes: "bills"),
        new("rate", "Rate", "PHP/kWh", StateClass: "measurement", Icon: "mdi:flash", Precision: 2),
        new("meter_reading", "Meter reading", "kWh", "energy", "total_increasing", Icon: "mdi:counter"),
        new("bill_date", "Bill date", DeviceClass: "date"),
        new("period_start", "Billing period start", DeviceClass: "date"),
        new("period_end", "Billing period end", DeviceClass: "date"),
        new("next_reading_date", "Next meter reading", DeviceClass: "timestamp", Icon: "mdi:calendar-clock", Midnight: true),
        new("daily_consumption", "Average daily consumption", "kWh", Icon: "mdi:chart-line", StateClass: "measurement"),
        new("daily_cost", "Average daily cost", Money, Icon: "mdi:cash", StateClass: "measurement", Precision: 2),
        new("monthly_consumption", "Average monthly consumption", "kWh", Icon: "mdi:chart-bar", StateClass: "measurement"),
        new("bill_first_seen", "Bill first seen", DeviceClass: "timestamp", Icon: "mdi:calendar-star"),
        new("posting_delay", "Bill posting delay", "d", "duration", "measurement", Category: Diagnostic),
        new("last_update", "Last update", DeviceClass: "timestamp", Category: Diagnostic),
        new("session_expires", "Sign-in expires", DeviceClass: "timestamp", Category: Diagnostic),
    ];

    /// <summary>Topics of entities that older versions had. An empty message removes them from Home Assistant.</summary>
    public static IEnumerable<string> Removed(string prefix) => [$"homeassistant/sensor/{prefix}/advance_paid/config"];

    public static IEnumerable<(string Topic, JsonObject Payload)> All(string prefix, string version)
    {
        foreach (var s in Sensors)
        {
            var p = Base(prefix, version, s.Key, s.Name, "sensor", s.Icon, s.Category);
            p["state_topic"] = $"{prefix}/state";
            p["value_template"] = s.Midnight ? Midnight(s.Key) : $"{{{{ value_json.{s.Key} }}}}";
            Set(p, "unit_of_measurement", s.Unit);
            Set(p, "device_class", s.DeviceClass);
            Set(p, "state_class", s.StateClass);
            if (s.Precision is { } precision)
            {
                p["suggested_display_precision"] = precision;
            }
            if (s.LastReset is not null)
            {
                p["last_reset_value_template"] = Midnight(s.LastReset);
            }
            if (s.Attributes is { } attributes)
            {
                p["json_attributes_topic"] = $"{prefix}/{attributes}";
            }
            yield return ($"homeassistant/sensor/{prefix}/{s.Key}/config", p);
        }

        var signIn = Base(prefix, version, "sign_in_needed", "Sign-in needed", "binary_sensor", null, Diagnostic);
        signIn["state_topic"] = $"{prefix}/sign_in_needed";
        signIn["device_class"] = "problem";
        yield return ($"homeassistant/binary_sensor/{prefix}/sign_in_needed/config", signIn);

        var refresh = Base(prefix, version, "refresh", "Refresh", "button", "mdi:refresh", null);
        refresh["command_topic"] = $"{prefix}/command";
        refresh["payload_press"] = "refresh";
        yield return ($"homeassistant/button/{prefix}/refresh/config", refresh);
    }

    private static string Midnight(string key) => $"{{{{ value_json.{key} ~ 'T00:00:00+08:00' if value_json.{key} else none }}}}";

    private static JsonObject Base(string prefix, string version, string key, string name, string domain, string? icon, string? category)
    {
        var p = new JsonObject
        {
            ["name"] = name,
            ["unique_id"] = $"{prefix}_{key}",
            ["default_entity_id"] = $"{domain}.{prefix}_{key}",
            ["availability_topic"] = $"{prefix}/status",
            ["device"] = new JsonObject
            {
                ["identifiers"] = new JsonArray(prefix),
                ["name"] = "Meralco Bill",
                ["manufacturer"] = "Meralco (unofficial)",
                ["model"] = "My Meralco account",
                ["sw_version"] = version,
            },
            ["origin"] = new JsonObject { ["name"] = "Meralco Bill", ["sw_version"] = version, ["support_url"] = "https://github.com/dani-rodr/meralco-ha-addon" },
        };
        Set(p, "icon", icon);
        Set(p, "entity_category", category);
        return p;
    }

    private static void Set(JsonObject p, string key, string? value)
    {
        if (value is not null)
        {
            p[key] = value;
        }
    }
}
