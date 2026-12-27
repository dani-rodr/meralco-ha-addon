using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using MeralcoBill.Config;
using MeralcoBill.Login;
using MeralcoBill.Meralco;
using MeralcoBill.Polling;
using MeralcoBill.Shared;

namespace MeralcoBill.Web;

/// <summary>The add-on page (Home Assistant ingress): bill summary, and the sign-in window over noVNC.</summary>
public static class WebUi
{
    private static readonly IPAddress Ingress = IPAddress.Parse("172.30.32.2");

    public static WebApplication Build(Runtime runtime, MeralcoApi api, LoginBrowser login, BillPoller poller)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(runtime.InAddon ? IPAddress.Any : IPAddress.Loopback, 8099));
        var app = builder.Build();

        if (runtime.InAddon)
        {
            // Only Home Assistant's ingress may talk to this page; it has already checked who the user is.
            app.Use((ctx, next) =>
            {
                if (ctx.Connection.RemoteIpAddress is { } ip && ip.MapToIPv4().Equals(Ingress))
                {
                    return next(ctx);
                }
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            });
        }
        app.UseWebSockets();
        // The version in each address makes proxies and phones fetch new files after an update.
        var version = typeof(WebUi).Assembly.GetName().Version!.ToString(3);
        var index = File.ReadAllText(Path.Combine(builder.Environment.WebRootPath, "index.html")).Replace("{version}", version, StringComparison.Ordinal);
        app.MapGet("/", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Text(index, "text/html");
        });
        app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });

        app.MapGet("/api/status", () => Results.Text(new JsonObject
        {
            ["signedIn"] = api.SignedIn && !poller.SignInNeeded,
            ["remembered"] = login.Remembered,
            ["canRenew"] = api.Current?.CanRenew ?? false,
            ["login"] = login.State.ToString(),
            ["loginMessage"] = login.Message,
            ["problem"] = poller.Problem,
            ["nextCheck"] = poller.NextCheck?.ToString("O"),
            ["state"] = poller.State.DeepClone(),
            ["charges"] = poller.Charges.DeepClone(),
        }.ToJsonString(), "application/json"));
        app.MapPost("/api/login/start", () => { login.Start(); return Results.NoContent(); });
        app.MapPost("/api/login/stop", async () => { await login.StopAsync(); return Results.NoContent(); });
        app.MapPost("/api/refresh", () => { poller.RefreshNow(); return Results.NoContent(); });
        app.MapPost("/api/signout", async (CancellationToken ct) => { await login.ForgetAsync(); await api.SignOutAsync(ct); poller.RefreshNow(); return Results.NoContent(); });
        app.MapPost("/api/page-error", async (HttpRequest request, CancellationToken ct) =>
        {
            var buffer = new byte[300];
            var n = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, n);
            Log.Warn($"page: {new string([.. text.Where(c => !char.IsControl(c))])}");
            return Results.NoContent();
        });
        app.Map("/vnc", VncAsync);
        return app;
    }

    /// <summary>Carries VNC between the browser's WebSocket and x11vnc, which only listens inside the container.</summary>
    private static async Task VncAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        using var vnc = new TcpClient();
        try
        {
            await vnc.ConnectAsync(IPAddress.Loopback, LoginBrowser.VncPort, ctx.RequestAborted);
        }
        catch (SocketException)
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        var offered = ctx.WebSockets.WebSocketRequestedProtocols;
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync(offered.Contains("binary") ? "binary" : null);
        await using var stream = vnc.GetStream();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        try
        {
            await Task.WhenAny(ToVncAsync(ws, stream, stop.Token), ToBrowserAsync(ws, stream, stop.Token));
        }
        finally
        {
            await stop.CancelAsync();
        }
        if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            }
            catch (WebSocketException)
            {
            }
        }
    }

    private static async Task ToVncAsync(WebSocket ws, NetworkStream vnc, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (await ws.ReceiveAsync(buffer.AsMemory(), ct) is { MessageType: not WebSocketMessageType.Close } part)
            {
                await vnc.WriteAsync(buffer.AsMemory(0, part.Count), ct);
            }
        }
        catch (Exception e) when (e is IOException or WebSocketException or OperationCanceledException)
        {
        }
    }

    private static async Task ToBrowserAsync(WebSocket ws, NetworkStream vnc, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (await vnc.ReadAsync(buffer, ct) is > 0 and var n)
            {
                await ws.SendAsync(buffer.AsMemory(0, n), WebSocketMessageType.Binary, true, ct);
            }
        }
        catch (Exception e) when (e is IOException or WebSocketException or OperationCanceledException)
        {
        }
    }
}
