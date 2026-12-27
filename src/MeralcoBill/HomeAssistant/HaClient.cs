using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeralcoBill.Config;
using MeralcoBill.Shared;

namespace MeralcoBill.HomeAssistant;

public sealed record MqttBroker(string Host, int Port, string? Username, string? Password);

/// <summary>Home Assistant REST (through the Supervisor proxy in the add-on). Failures are logged, never thrown.</summary>
public sealed class HaClient(HttpClient http, Runtime runtime, AddonOptions options)
{
    private const string SignInNotification = "meralco_bill_sign_in";

    public async Task SignInNeededAsync(CancellationToken ct)
    {
        const string text = "My Meralco needs you to sign in again. Open the Meralco Bill page in the sidebar and choose Sign in.";
        await CallAsync("persistent_notification", "create", new JsonObject { ["notification_id"] = SignInNotification, ["title"] = "Meralco needs login", ["message"] = text }, ct);
        await PushAsync("Meralco needs login", text, "meralco-login", ct);
    }

    public Task SignInOkAsync(CancellationToken ct) =>
        CallAsync("persistent_notification", "dismiss", new JsonObject { ["notification_id"] = SignInNotification }, ct);

    public Task PushAsync(string title, string message, string tag, CancellationToken ct) => options.NotifyService.Length == 0
        ? Task.CompletedTask
        : CallAsync("notify", options.NotifyService, new JsonObject { ["title"] = title, ["message"] = message, ["data"] = new JsonObject { ["tag"] = tag } }, ct);

    /// <summary>A number helper's value. Exists is false when Home Assistant does not have it; null when it could not be asked.</summary>
    public async Task<(bool Exists, decimal? Value)?> NumberAsync(string entityId, CancellationToken ct)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, $"states/{Uri.EscapeDataString(entityId)}", null, ct);
        return status switch
        {
            HttpStatusCode.OK => (true, Json.Number(body?["state"])),
            HttpStatusCode.NotFound => (false, null),
            _ => null,
        };
    }

    public async Task<bool> SetNumberAsync(string entityId, decimal value, CancellationToken ct) =>
        (await SendAsync(HttpMethod.Post, $"services/{entityId.Split('.')[0]}/set_value", new JsonObject { ["entity_id"] = entityId, ["value"] = value }, ct)).Status == HttpStatusCode.OK;

    /// <summary>What each energy sensor showed at the end of an hour, from long-term statistics. Sensors without a row are left out; null when it could not be asked.</summary>
    public async Task<IReadOnlyDictionary<string, decimal>?> EnergyAtAsync(DateTimeOffset hourEnd, string[] entityIds, CancellationToken ct)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "services/recorder/get_statistics?return_response", new JsonObject
        {
            ["start_time"] = hourEnd.AddHours(-1).ToString("O"),
            ["end_time"] = hourEnd.ToString("O"),
            ["statistic_ids"] = new JsonArray([.. entityIds.Select(e => (JsonNode?)e)]),
            ["period"] = "hour",
            ["types"] = new JsonArray("state"),
        }, ct);
        if (status != HttpStatusCode.OK)
        {
            return null;
        }
        var statistics = body?["service_response"]?["statistics"];
        return entityIds.Select(e => (Id: e, Value: Json.Number((statistics?[e] as JsonArray)?.FirstOrDefault()?["state"])))
            .Where(e => e.Value is not null).ToDictionary(e => e.Id, e => e.Value!.Value);
    }

    /// <summary>Broker details from the Supervisor, or MQTT_HOST and friends in local runs.</summary>
    public async Task<MqttBroker?> MqttBrokerAsync(CancellationToken ct)
    {
        if (!runtime.InAddon)
        {
            return Environment.GetEnvironmentVariable("MQTT_HOST") is { Length: > 0 } host
                ? new MqttBroker(host, int.TryParse(Environment.GetEnvironmentVariable("MQTT_PORT"), out var p) ? p : 1883,
                    Environment.GetEnvironmentVariable("MQTT_USERNAME"), Environment.GetEnvironmentVariable("MQTT_PASSWORD"))
                : null;
        }
        using var req = new HttpRequestMessage(HttpMethod.Get, "http://supervisor/services/mqtt");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", runtime.HaToken);
        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode || JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))?["data"] is not JsonObject data || Json.Text(data["host"]) is not { } h)
        {
            return null;
        }
        return new MqttBroker(h, (int)(Json.Number(data["port"]) ?? 1883), Json.Text(data["username"]), Json.Text(data["password"]));
    }

    private Task CallAsync(string domain, string service, JsonObject data, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"services/{domain}/{service}", data, ct);

    private async Task<(HttpStatusCode? Status, JsonNode? Body)> SendAsync(HttpMethod method, string path, JsonObject? data, CancellationToken ct)
    {
        if (runtime.HaBaseUrl is null || string.IsNullOrEmpty(runtime.HaToken))
        {
            return (null, null);
        }
        try
        {
            using var req = new HttpRequestMessage(method, $"{runtime.HaBaseUrl}/api/{path}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", runtime.HaToken);
            req.Content = data is null ? null : new StringContent(data.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                if (resp.StatusCode != HttpStatusCode.NotFound)
                {
                    Log.Warn($"Home Assistant {path} answered HTTP {(int)resp.StatusCode}");
                }
                return (resp.StatusCode, null);
            }
            var text = await resp.Content.ReadAsStringAsync(ct);
            return (resp.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            Log.Warn($"Home Assistant {path} failed: {e.GetType().Name}");
            return (null, null);
        }
    }
}
