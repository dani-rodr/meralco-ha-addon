using System.Net.Http.Headers;
using System.Text;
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

    private async Task CallAsync(string domain, string service, JsonObject data, CancellationToken ct)
    {
        if (runtime.HaBaseUrl is null || string.IsNullOrEmpty(runtime.HaToken))
        {
            return;
        }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{runtime.HaBaseUrl}/api/services/{domain}/{service}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", runtime.HaToken);
            req.Content = new StringContent(data.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn($"Home Assistant {domain}.{service} answered HTTP {(int)resp.StatusCode}");
            }
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            Log.Warn($"Home Assistant {domain}.{service} failed: {e.GetType().Name}");
        }
    }
}
