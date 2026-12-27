using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeralcoBill.Config;
using MeralcoBill.Meralco;
using MeralcoBill.Shared;

namespace MeralcoBill.Login;

public enum LoginState { Idle, Starting, WaitingForUser, Finishing, Done, Failed }

/// <summary>
/// The sign-in window: a normal Chromium on a virtual screen that the user drives from the add-on page. The add-on
/// never types anything and never looks at pages outside My Meralco. DevTools is attached only while the tab is on the
/// My Meralco site, so it is off during the Google sign-in. The browser profile is deleted afterwards, unless the user
/// asked to keep it (remember_browser).
/// </summary>
public sealed class LoginBrowser(Runtime runtime, bool remember, Func<Session, CancellationToken, Task> onSignedIn)
{
    public const int Width = 540, Height = 960, VncPort = 5900;
    private const int DevToolsPort = 9222;
    private const string Display = ":99";
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(15);

    private readonly string _kept = Path.Combine(runtime.DataDir, "browser");
    private readonly Lock _lock = new();
    private CancellationTokenSource? _cts;
    private Task _run = Task.CompletedTask;

    public LoginState State { get; private set; }
    public string? Message { get; private set; }
    public bool Remembered => Directory.Exists(_kept);

    public void Start()
    {
        lock (_lock)
        {
            if (!_run.IsCompleted)
            {
                return;
            }
            (State, Message) = (LoginState.Starting, null);
            _cts = new CancellationTokenSource(Limit);
            var token = _cts.Token;
            _run = Task.Run(() => RunAsync(token), CancellationToken.None);
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task run;
        lock (_lock)
        {
            (cts, run) = (_cts, _run);
        }
        if (cts is not null && !run.IsCompleted)
        {
            await cts.CancelAsync();
        }
        await run;
    }

    /// <summary>Closes the window and deletes the kept browser profile, Google login included.</summary>
    public async Task ForgetAsync()
    {
        await StopAsync();
        Delete(_kept);
        (State, Message) = (LoginState.Idle, null);
    }

    /// <summary>Checks that the programs the sign-in window needs are installed and start.</summary>
    public static async Task<bool> CheckAsync(CancellationToken ct)
    {
        var dir = Directory.CreateTempSubdirectory("meralco-login-").FullName;
        var processes = new List<Process>();
        try
        {
            await StartProcessesAsync(processes, dir, Path.Combine(dir, "profile"), new Uri("about:blank"), ct);
            Console.WriteLine($"sign-in browser starts: {(await TabsAsync(ct)).Count} tab(s)");
            return true;
        }
        finally
        {
            CleanUp(processes, dir);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var dir = Directory.CreateTempSubdirectory("meralco-login-").FullName;
        var processes = new List<Process>();
        try
        {
            if (!remember)
            {
                Delete(_kept);
            }
            await StartProcessesAsync(processes, dir, remember ? _kept : Path.Combine(dir, "profile"), runtime.AppUrl, ct);
            State = LoginState.WaitingForUser;
            Log.Info("sign-in window is open");
            var session = await WatchAsync(ct);
            State = LoginState.Finishing;
            await CloseBrowserAsync(processes);
            CleanUp(processes, dir); // before the token is used elsewhere: the app in the browser must not renew it too
            await onSignedIn(session, CancellationToken.None);
            (State, Message) = (LoginState.Done, session.CanRenew
                ? "Signed in. The session renews itself from here."
                : "Signed in, but the app did not show how it renews the session. You will be asked to sign in again when it expires.");
            Log.Info($"signed in to My Meralco (renewal {(session.CanRenew ? "known" : "NOT known")})");
        }
        catch (OperationCanceledException)
        {
            (State, Message) = (LoginState.Idle, "The sign-in window was closed.");
        }
        catch (Exception e)
        {
            (State, Message) = (LoginState.Failed, $"The sign-in window failed: {e.Message}");
            Log.Error($"sign-in window failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            await CloseBrowserAsync(processes);
            CleanUp(processes, dir);
        }
    }

    /// <summary>Lets Chromium save its logins. Killing it would lose the newest ones, which is fine when nothing is kept.</summary>
    private async Task CloseBrowserAsync(List<Process> processes)
    {
        if (!remember || processes.Count == 0)
        {
            return;
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            var info = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{DevToolsPort}/json/version", limit.Token));
            await using var browser = await DevTools.ConnectAsync(new Uri((string)info!["webSocketDebuggerUrl"]!), limit.Token);
            await browser.SendAsync("Browser.close", null, limit.Token);
            await processes[^1].WaitForExitAsync(limit.Token);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or System.Net.WebSockets.WebSocketException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            Log.Debug($"the browser did not close by itself: {e.GetType().Name}");
        }
    }

    private async Task<Session> WatchAsync(CancellationToken ct)
    {
        var capture = new SessionCapture(runtime.ApiBase);
        while (true)
        {
            var tab = (await TabsAsync(ct)).FirstOrDefault(t => t.Url.Host == runtime.AppUrl.Host);
            if (tab.Socket is not null)
            {
                await using var devTools = await DevTools.ConnectAsync(tab.Socket, ct);
                if (await WatchTabAsync(devTools, capture, ct) is { } session)
                {
                    return session;
                }
            }
            await Task.Delay(400, ct);
        }
    }

    /// <summary>Follows one visit to My Meralco. Returns null when the tab moves on (to Google, for example).</summary>
    private async Task<Session?> WatchTabAsync(DevTools tab, SessionCapture capture, CancellationToken ct)
    {
        await tab.SendAsync("Network.enable", null, ct);
        await tab.SendAsync("Page.enable", null, ct);
        var learnUntil = DateTimeOffset.MaxValue;
        var forced = false;
        while (true)
        {
            if (capture.SignedIn && capture.Session is { } session)
            {
                if (session.CanRenew || DateTimeOffset.UtcNow > learnUntil)
                {
                    return session;
                }
                if (learnUntil == DateTimeOffset.MaxValue)
                {
                    // Learn how the app renews its session: reload it and answer one bill request with "token expired".
                    // This happens only inside this browser. A sign-out request is held back meanwhile, so that the new
                    // session survives if the app reacts differently.
                    State = LoginState.Finishing;
                    learnUntil = DateTimeOffset.UtcNow.AddSeconds(60);
                    await tab.SendAsync("Fetch.enable", new JsonObject
                    {
                        ["patterns"] = new JsonArray(
                            new JsonObject { ["urlPattern"] = $"{runtime.ApiBase}*bill/*", ["requestStage"] = "Response" },
                            new JsonObject { ["urlPattern"] = $"{runtime.ApiBase}*logout*", ["requestStage"] = "Request" }),
                    }, ct);
                    await tab.SendAsync("Page.reload", null, ct);
                }
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(1000);
            try
            {
                if (!await tab.Events.WaitToReadAsync(wait.Token))
                {
                    return null; // tab closed
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                continue;
            }
            while (tab.Events.TryRead(out var e))
            {
                switch (e.Method)
                {
                    case "Page.frameNavigated" when e.Params["frame"] is JsonObject frame && frame["parentId"] is null
                        && Uri.TryCreate(Json.Text(frame["url"]), UriKind.Absolute, out var url) && url.Host != runtime.AppUrl.Host:
                        return null;
                    case "Network.requestWillBeSent":
                        var request = e.Params["request"]!;
                        capture.OnRequest(Id(e.Params), (string)request["url"]!, (string)request["method"]!,
                            (request["headers"] as JsonObject ?? []).Select(h => KeyValuePair.Create(h.Key, Json.Text(h.Value) ?? "")));
                        break;
                    case "Network.responseReceived":
                        capture.OnResponse(Id(e.Params), (int)Json.Number(e.Params["response"]!["status"])!);
                        break;
                    case "Network.loadingFinished" when capture.WantsBody(Id(e.Params)):
                        try
                        {
                            var body = await tab.SendAsync("Network.getResponseBody", new JsonObject { ["requestId"] = Id(e.Params) }, ct);
                            capture.OnBody(Id(e.Params), Json.Text(body["body"]) ?? "");
                        }
                        catch (InvalidOperationException)
                        {
                            // The page moved on and the body is gone; a later request will do.
                        }
                        break;
                    case "Fetch.requestPaused":
                        forced |= await AnswerPausedAsync(tab, e.Params, forced, ct);
                        break;
                }
            }
        }
    }

    private static string Id(JsonObject p) => Json.Text(p["requestId"]) ?? "";

    /// <summary>Returns true when it answered with the one "token expired".</summary>
    private static async Task<bool> AnswerPausedAsync(DevTools tab, JsonObject p, bool alreadyForced, CancellationToken ct)
    {
        var id = new JsonObject { ["requestId"] = Id(p) };
        var status = (int)(Json.Number(p["responseStatusCode"]) ?? 0);
        if (status == 0 && p["responseErrorReason"] is null)
        {
            id["errorReason"] = "Aborted";
            await tab.SendAsync("Fetch.failRequest", id, ct);
            return false;
        }
        if (alreadyForced || Json.Text(p["request"]?["method"]) != "GET" || status is < 200 or >= 300)
        {
            await tab.SendAsync("Fetch.continueRequest", id, ct);
            return false;
        }
        var headers = (p["responseHeaders"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(h => Json.Text(h["name"])!.StartsWith("access-control-", StringComparison.OrdinalIgnoreCase))
            .Select(h => (JsonNode?)h.DeepClone())
            .Append(new JsonObject { ["name"] = "Content-Type", ["value"] = "application/json" });
        id["responseCode"] = 401;
        id["responseHeaders"] = new JsonArray([.. headers]);
        id["body"] = Convert.ToBase64String("{\"msg\":\"Token has expired\"}"u8);
        await tab.SendAsync("Fetch.fulfillRequest", id, ct);
        return true;
    }

    private static async Task StartProcessesAsync(List<Process> processes, string dir, string userData, Uri url, CancellationToken ct)
    {
        Process Run(string file, params string[] args)
        {
            var info = new ProcessStartInfo(file, args) { RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = dir };
            info.Environment["DISPLAY"] = Display;
            info.Environment["HOME"] = dir;
            info.Environment.Remove("SUPERVISOR_TOKEN");
            var p = Process.Start(info) ?? throw new InvalidOperationException($"could not start {file}");
            p.OutputDataReceived += (_, _) => { };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            processes.Add(p);
            return p;
        }

        Run("Xvfb", Display, "-screen", "0", $"{Width}x{Height}x24", "-nolisten", "tcp");
        // Chromium's "Save password?" bubble would cover the OTP field on this narrow screen.
        var profile = userData;
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(profile);
        }
        else
        {
            Directory.CreateDirectory(profile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        // A lock left by an earlier container would make Chromium refuse the profile.
        foreach (var name in new[] { "SingletonLock", "SingletonSocket", "SingletonCookie" })
        {
            File.Delete(Path.Combine(profile, name));
        }
        var preferences = Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "Default")).FullName, "Preferences");
        if (!File.Exists(preferences))
        {
            await File.WriteAllTextAsync(preferences,
            """{"credentials_enable_service":false,"credentials_enable_autosignin":false,"profile":{"password_manager_enabled":false},"autofill":{"profile_enabled":false,"credit_card_enabled":false}}""", ct);
        }
        await WaitForAsync(() => Task.FromResult(File.Exists($"/tmp/.X11-unix/X{Display[1..]}")), "the virtual screen", ct);
        Run("openbox");
        Run("x11vnc", "-display", Display, "-localhost", "-rfbport", VncPort.ToString(), "-forever", "-shared", "-nopw", "-quiet", "-noxdamage");
        // No --enable-automation and no headless mode: Google refuses browsers that say they are automated.
        Run(Chromium(), $"--app={url}", $"--user-data-dir={profile}", $"--disk-cache-dir={Path.Combine(dir, "cache")}", "--hide-crash-restore-bubble", $"--remote-debugging-port={DevToolsPort}",
            "--remote-debugging-address=127.0.0.1", $"--window-size={Width},{Height}", "--window-position=0,0", "--start-maximized",
            "--no-sandbox", "--test-type", "--no-first-run", "--no-default-browser-check", "--disable-dev-shm-usage",
            "--disable-gpu", "--enable-unsafe-swiftshader", "--disable-sync", "--disable-features=Translate", "--password-store=basic", "--lang=en-US");
        await WaitForAsync(async () => (await TabsAsync(ct)).Count > 0, "the browser", ct);
    }

    private static string Chromium() =>
        Environment.GetEnvironmentVariable("CHROMIUM") ?? new[] { "/usr/bin/chromium-browser", "/usr/bin/chromium", "/usr/bin/google-chrome" }.First(File.Exists);

    private static async Task WaitForAsync(Func<Task<bool>> ready, string what, CancellationToken ct)
    {
        for (var i = 0; i < 240; i++)
        {
            if (await ready())
            {
                return;
            }
            await Task.Delay(250, ct);
        }
        throw new TimeoutException($"{what} did not start");
    }

    private static async Task<List<(Uri Url, Uri Socket)>> TabsAsync(CancellationToken ct)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            var tabs = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{DevToolsPort}/json/list", ct)) as JsonArray ?? [];
            return [.. tabs.OfType<JsonObject>()
                .Where(t => Json.Text(t["type"]) == "page" && t["webSocketDebuggerUrl"] is not null)
                .Select(t => (Uri.TryCreate(Json.Text(t["url"]), UriKind.Absolute, out var u) ? u : new Uri("about:blank"), new Uri((string)t["webSocketDebuggerUrl"]!)))];
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return [];
        }
    }

    private static void CleanUp(List<Process> processes, string dir)
    {
        foreach (var p in Enumerable.Reverse(processes))
        {
            try
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
            }
            catch (InvalidOperationException)
            {
            }
            p.Dispose();
        }
        processes.Clear();
        File.Delete($"/tmp/.X{Display[1..]}-lock");
        File.Delete($"/tmp/.X11-unix/X{Display[1..]}");
        Delete(dir);
    }

    private static void Delete(string dir)
    {
        for (var i = 0; i < 5 && Directory.Exists(dir); i++)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                Thread.Sleep(200);
            }
        }
    }
}
