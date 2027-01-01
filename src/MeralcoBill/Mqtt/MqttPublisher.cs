using System.Collections.Concurrent;
using MeralcoBill.HomeAssistant;
using MeralcoBill.Shared;
using MQTTnet;
using MQTTnet.Protocol;

namespace MeralcoBill.Mqtt;

/// <summary>Keeps the broker connection up and republishes everything after a reconnect or a Home Assistant restart.</summary>
public sealed class MqttPublisher(Func<CancellationToken, Task<MqttBroker?>> findBroker, string prefix, string version, Action onRefresh) : IDisposable
{
    private readonly IMqttClient _client = new MqttClientFactory().CreateMqttClient();
    private readonly ConcurrentDictionary<string, string> _values = new();

    public bool Connected => _client.IsConnected;

    /// <summary>Publishes now if connected; otherwise on the next connect.</summary>
    public async Task SetAsync(string topic, string payload, CancellationToken ct)
    {
        _values[$"{prefix}/{topic}"] = payload;
        if (_client.IsConnected)
        {
            await SendAsync($"{prefix}/{topic}", payload, ct);
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _client.ApplicationMessageReceivedAsync += async e =>
        {
            var payload = e.ApplicationMessage.ConvertPayloadToString();
            if (e.ApplicationMessage.Topic == "homeassistant/status" && payload == "online")
            {
                await PublishAllAsync(ct);
            }
            else if (e.ApplicationMessage.Topic == $"{prefix}/command" && payload == "refresh")
            {
                onRefresh();
            }
        };
        var warned = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_client.IsConnected)
                {
                    if (await findBroker(ct) is { } broker)
                    {
                        await ConnectAsync(broker, ct);
                        warned = false;
                    }
                    else if (!warned)
                    {
                        Log.Warn("no MQTT broker found; install and start Mosquitto, then the sensors will appear");
                        warned = true;
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (!warned)
                {
                    Log.Warn($"MQTT connection failed ({e.GetType().Name}); retrying");
                    warned = true;
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ContinueWith(_ => { }, CancellationToken.None);
        }
        if (_client.IsConnected)
        {
            await SendAsync($"{prefix}/status", "offline", CancellationToken.None);
            await _client.DisconnectAsync();
        }
    }

    private async Task ConnectAsync(MqttBroker broker, CancellationToken ct)
    {
        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(broker.Host, broker.Port)
            .WithClientId($"{prefix}-addon")
            .WithWillTopic($"{prefix}/status").WithWillPayload("offline").WithWillRetain().WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        if (broker.Username is not null)
        {
            options = options.WithCredentials(broker.Username, broker.Password);
        }
        await _client.ConnectAsync(options.Build(), ct);
        await _client.SubscribeAsync("homeassistant/status", cancellationToken: ct);
        await _client.SubscribeAsync($"{prefix}/command", cancellationToken: ct);
        await PublishAllAsync(ct);
        Log.Info($"connected to MQTT at {broker.Host}:{broker.Port}");
    }

    private async Task PublishAllAsync(CancellationToken ct)
    {
        foreach (var topic in Discovery.Removed(prefix))
        {
            await SendAsync(topic, "", ct);
        }
        foreach (var (topic, payload) in Discovery.All(prefix, version))
        {
            await SendAsync(topic, payload.ToJsonString(), ct);
        }
        foreach (var (topic, payload) in _values)
        {
            await SendAsync(topic, payload, ct);
        }
        await SendAsync($"{prefix}/status", "online", ct);
    }

    private Task SendAsync(string topic, string payload, CancellationToken ct) => _client.PublishAsync(new MqttApplicationMessageBuilder()
        .WithTopic(topic).WithPayload(payload).WithRetainFlag().WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build(), ct);

    public void Dispose() => _client.Dispose();
}
