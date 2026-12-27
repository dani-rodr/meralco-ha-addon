using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace MeralcoBill.Login;

/// <summary>A minimal Chrome DevTools Protocol connection to one tab.</summary>
public sealed class DevTools : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly Channel<(string Method, JsonObject Params)> _events = Channel.CreateUnbounded<(string, JsonObject)>();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task _reader = Task.CompletedTask;
    private int _nextId;

    public ChannelReader<(string Method, JsonObject Params)> Events => _events.Reader;
    public bool Open => _socket.State == WebSocketState.Open;

    public static async Task<DevTools> ConnectAsync(Uri url, CancellationToken ct)
    {
        var tab = new DevTools();
        await tab._socket.ConnectAsync(url, ct);
        tab._reader = Task.Run(tab.ReadAsync, CancellationToken.None);
        return tab;
    }

    public async Task<JsonObject> SendAsync(string method, JsonObject? args, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var done = _pending[id] = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var message = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = args ?? [] };
        await _sendGate.WaitAsync(ct);
        try
        {
            await _socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendGate.Release();
        }
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
    }

    private async Task ReadAsync()
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await _socket.ReceiveAsync(buffer.AsMemory(), _stop.Token);
                    if (part.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }
                    message.Write(buffer, 0, part.Count);
                }
                while (!part.EndOfMessage);

                if (JsonNode.Parse(message.ToArray()) is not JsonObject o)
                {
                    continue;
                }
                if (o["id"] is { } id && _pending.TryRemove((int)id, out var waiting))
                {
                    if (o["error"] is JsonObject error)
                    {
                        waiting.TrySetException(new InvalidOperationException($"DevTools: {error["message"]}"));
                    }
                    else
                    {
                        waiting.TrySetResult(o["result"] as JsonObject ?? []);
                    }
                }
                else if (o["method"] is { } method)
                {
                    _events.Writer.TryWrite(((string)method!, o["params"] as JsonObject ?? []));
                }
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            _events.Writer.TryComplete();
            foreach (var waiting in _pending.Values)
            {
                waiting.TrySetException(new IOException("the browser tab closed"));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _socket.Abort();
        await _reader;
        _socket.Dispose();
    }
}
