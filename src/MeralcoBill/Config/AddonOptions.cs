using Cronos;
using MeralcoBill.Shared;

namespace MeralcoBill.Config;

/// <summary>
/// The add-on options (config.yaml `options`), read from /data/options.json, or from MERALCO_* env vars in local runs.
/// Defaults here must match config.yaml (a unit test checks it).
/// </summary>
public sealed record AddonOptions
{
    public string CheckSchedule { get; init; } = "0 9 * * *";
    public string ServiceId { get; init; } = "";
    public bool RememberBrowser { get; init; }
    public string MqttTopicPrefix { get; init; } = "meralco_bill";
    public string NotifyService { get; init; } = "";
    public bool NotifyNewBill { get; init; } = true;
    public bool NotifyUnpaid { get; init; } = true;
    public bool NotifyPayment { get; init; } = true;
    public bool TrackMeter { get; init; } = true;
    public string EnergyEntity { get; init; } = "sensor.energy_total";
    public string OffsetEntity { get; init; } = "input_number.energy_offset";
    public string LastReadingEntity { get; init; } = "input_number.last_month_reading";
    public string UnmeasuredWattsEntity { get; init; } = "input_number.wattage_unaccounted";
    public string UnmeasuredEnergyEntity { get; init; } = "sensor.energy_miscellaneous";
    public string LogLevel { get; init; } = "info";

    public static readonly string[] Keys =
        ["check_schedule", "service_id", "remember_browser", "mqtt_topic_prefix", "notify_service", "notify_new_bill", "notify_unpaid", "notify_payment", "track_meter",
         "energy_entity", "offset_entity", "last_reading_entity", "unmeasured_watts_entity", "unmeasured_energy_entity", "log_level"];

    public static AddonOptions Load(string path = "/data/options.json", Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var file = PrivateFile.ReadJson(path);
        return From(key => file is not null ? Json.Text(file[key]) : env("MERALCO_" + key.ToUpperInvariant()));
    }

    internal static AddonOptions From(Func<string, string?> get)
    {
        var d = new AddonOptions();
        string Str(string key, string fallback) => get(key) is { } v && v.Trim().Length > 0 ? v.Trim() : fallback;
        bool Flag(string key, bool fallback) => bool.TryParse(get(key), out var b) ? b : fallback;
        return new AddonOptions
        {
            CheckSchedule = Str("check_schedule", d.CheckSchedule),
            ServiceId = Str("service_id", d.ServiceId).Replace(" ", "", StringComparison.Ordinal),
            RememberBrowser = Flag("remember_browser", d.RememberBrowser),
            MqttTopicPrefix = Str("mqtt_topic_prefix", d.MqttTopicPrefix).Trim('/'),
            NotifyService = Str("notify_service", d.NotifyService).Replace("notify.", "", StringComparison.Ordinal),
            NotifyNewBill = Flag("notify_new_bill", d.NotifyNewBill),
            NotifyUnpaid = Flag("notify_unpaid", d.NotifyUnpaid),
            NotifyPayment = Flag("notify_payment", d.NotifyPayment),
            TrackMeter = Flag("track_meter", d.TrackMeter),
            EnergyEntity = Str("energy_entity", d.EnergyEntity),
            OffsetEntity = Str("offset_entity", d.OffsetEntity),
            LastReadingEntity = Str("last_reading_entity", d.LastReadingEntity),
            UnmeasuredWattsEntity = Str("unmeasured_watts_entity", d.UnmeasuredWattsEntity),
            UnmeasuredEnergyEntity = Str("unmeasured_energy_entity", d.UnmeasuredEnergyEntity),
            LogLevel = Str("log_level", d.LogLevel),
        };
    }

    /// <summary>The schedule, or the daily default (with an error in the log) when the option is not valid cron.</summary>
    public CronExpression Schedule()
    {
        if (CronExpression.TryParse(CheckSchedule, out var cron))
        {
            return cron;
        }
        var fallback = new AddonOptions().CheckSchedule;
        Log.Error($"check_schedule \"{CheckSchedule}\" is not a valid cron expression; using \"{fallback}\"");
        return CronExpression.Parse(fallback);
    }
}

/// <summary>Where files go and how Home Assistant is reached.</summary>
public sealed record Runtime(string DataDir, string? HaBaseUrl, string? HaToken, bool InAddon, Uri ApiBase, Uri AppUrl)
{
    public static Runtime Detect(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var api = new Uri(env("MERALCO_API_BASE") is { Length: > 0 } a ? a : "https://api-morevamp.meco-soldel.com/production/");
        var app = new Uri(env("MERALCO_APP_URL") is { Length: > 0 } u ? u : "https://mymeralco.com.ph/");
        return env("SUPERVISOR_TOKEN") is { Length: > 0 } token
            ? new Runtime("/data", "http://supervisor/core", token, true, api, app)
            : new Runtime(env("MERALCO_DATA_DIR") ?? Path.Combine(Environment.CurrentDirectory, "data"),
                env("HA_URL")?.TrimEnd('/'), env("HA_TOKEN"), false, api, app);
    }
}
