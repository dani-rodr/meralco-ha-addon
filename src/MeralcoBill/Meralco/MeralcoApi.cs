using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MeralcoBill.Shared;

namespace MeralcoBill.Meralco;

/// <summary>The session is gone and only a new sign-in helps.</summary>
public sealed class SignInNeededException(string message) : Exception(message);

/// <summary>
/// Read-only client for the API behind the My Meralco app. It only ever sends GET requests.
/// Renews the access token when it expires, saving a rotated refresh token before anything uses the new session.
/// </summary>
public sealed partial class MeralcoApi(HttpClient http, Uri apiBase, SessionStore store, TimeProvider time)
{
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Session? _session = store.Load();
    private DateTimeOffset? _renewedAt;

    public bool SignedIn => _session is not null;
    public Session? Current => _session;

    public async Task AdoptAsync(Session session, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            store.Save(session);
            _session = session;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SignOutAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            store.Clear();
            _session = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<JsonNode?> BillListAsync(CancellationToken ct) => GetAsync("bill/list", ct);

    public Task<JsonNode?> ConsumptionAsync(string id, CancellationToken ct) => GetAsync($"bill/consumption/{Uri.EscapeDataString(id)}", ct);

    /// <summary>Paid bills of one service, newest first, which may go back further than the bill list.</summary>
    public Task<JsonNode?> PaidBillsAsync(string serviceId, int offset, int count, CancellationToken ct) =>
        GetAsync($"bill/sin/{Uri.EscapeDataString(serviceId)}/paid?offset={offset}&count={count}", ct);

    /// <summary>The app's Payment History. How it names the account is not known yet, so try the likely ways.</summary>
    public async Task ExplorePaymentsAsync(BillSummary bill, CancellationToken ct)
    {
        foreach (var path in new[] { "", $"/{bill.AccountNumber}", $"/{bill.ServiceId}", $"/can/{bill.AccountNumber}", $"/sin/{bill.ServiceId}" })
        {
            try
            {
                await GetAsync($"payment/transactions{path}?offset=0&count=10", ct);
                Log.Debug($"payments: way {path.Split('/').Length}{(path.Contains("/can/") || path.Length == 11 ? " can" : path.Length > 0 ? " sin" : "")} works");
            }
            catch (HttpRequestException e)
            {
                Log.Debug($"payments: {e.Message}");
            }
        }
    }

    /// <summary>The bill PDF. The API answers with either a link or base64 content.</summary>
    public async Task<byte[]> BillPdfAsync(string pdfId, CancellationToken ct)
    {
        var node = await GetAsync($"bill/pdf/{Uri.EscapeDataString(pdfId)}", ct);
        var candidates = Json.Objects(node).SelectMany(o => o).Select(p => Json.Text(p.Value)).Append(Json.Text(node));
        foreach (var value in candidates.OfType<string>())
        {
            if (Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps)
            {
                // A signed link on another host: never send it our token.
                using var resp = await http.GetAsync(url, ct);
                resp.EnsureSuccessStatusCode();
                if (await resp.Content.ReadAsByteArrayAsync(ct) is var bytes && IsPdf(bytes))
                {
                    return bytes;
                }
            }
            else if (DecodeBase64(value) is { } bytes)
            {
                return bytes;
            }
        }
        throw new InvalidDataException($"no PDF in the bill/pdf answer: {Json.Shape(node)}");
    }

    /// <summary>Renews the session now. Throws <see cref="SignInNeededException"/> when Meralco refuses.</summary>
    public async Task RenewAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await RenewLockedAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<JsonNode?> GetAsync(string path, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_session is null)
            {
                throw new SignInNeededException("not signed in to My Meralco");
            }
            if (Jwt.Expiry(_session.AccessToken) is { } exp && exp - ExpiryMargin <= time.GetUtcNow())
            {
                await RenewLockedAsync(ct);
            }
            var (status, body) = await SendAsync(new Uri(apiBase, path), _session!.AccessToken, ct);
            if (status == HttpStatusCode.Unauthorized)
            {
                await RenewLockedAsync(ct);
                (status, body) = await SendAsync(new Uri(apiBase, path), _session!.AccessToken, ct);
                if (status == HttpStatusCode.Unauthorized)
                {
                    throw new SignInNeededException("My Meralco refused a freshly renewed session");
                }
            }
            var name = path.Split('/', '?') is [var a, var b, ..] ? $"{a}/{b}" : path;
            if ((int)status is < 200 or >= 300)
            {
                throw new HttpRequestException($"My Meralco {name} answered HTTP {(int)status}", null, status);
            }
            Log.Debug($"{name}: {Json.Shape(body)}");
            return body;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RenewLockedAsync(CancellationToken ct)
    {
        if (_session is not { } s)
        {
            throw new SignInNeededException("not signed in to My Meralco");
        }
        if (!s.CanRenew)
        {
            throw new SignInNeededException("the My Meralco session expired and there is no way to renew it");
        }
        Log.Debug($"renewing through {PrivateRegex().Replace(s.RenewUrl!.AbsolutePath, "***")}");
        var (status, body) = await SendAsync(s.RenewUrl!, s.RefreshToken!, ct);
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.UnprocessableEntity)
        {
            var age = _renewedAt is { } at ? $"{(time.GetUtcNow() - at).TotalMinutes:0} minutes after the last renewal" : "first renewal since the add-on started";
            throw new SignInNeededException($"My Meralco refused to renew the session (HTTP {(int)status}, {Reason(body) ?? "no reason given"}; {age}, access token valid until {Local(Jwt.Expiry(s.AccessToken))}, sign-in valid until {Local(Jwt.Expiry(s.RefreshToken))})");
        }
        if ((int)status is < 200 or >= 300)
        {
            throw new HttpRequestException($"renewing the session answered HTTP {(int)status}", null, status);
        }
        var (access, refresh) = TokenFinder.Find(body);
        if (access is null)
        {
            // "Invalid refresh-token" comes with HTTP 200.
            if (Reason(body) is { } reason && reason.Contains("token", StringComparison.OrdinalIgnoreCase))
            {
                throw new SignInNeededException($"My Meralco refused to renew the session ({reason})");
            }
            throw new InvalidDataException($"no access token in the renewal answer (HTTP {(int)status}, {Reason(body) ?? "no reason given"}): {Json.Shape(body)}");
        }
        var renewed = s with { AccessToken = access, RefreshToken = refresh ?? s.RefreshToken };
        store.Save(renewed); // before use: a rotated refresh token would otherwise be lost in a crash
        _session = renewed;
        _renewedAt = time.GetUtcNow();
        var token = refresh is null ? "no refresh token in the answer" : refresh == s.RefreshToken ? "same refresh token" : "new refresh token";
        Log.Debug($"renewal answer: {Json.Shape(body)}");
        Log.Info($"session renewed ({token}), access valid until {Local(Jwt.Expiry(access))}, sign-in valid until {Local(Jwt.Expiry(renewed.RefreshToken))}");
    }

    private async Task<(HttpStatusCode, JsonNode?)> SendAsync(Uri url, string bearer, CancellationToken ct)
    {
        if (url.Host != apiBase.Host || url.Scheme != apiBase.Scheme)
        {
            throw new InvalidOperationException("refusing to send the Meralco token to another host");
        }
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        foreach (var (key, value) in _session?.Headers ?? new Dictionary<string, string>())
        {
            req.Headers.TryAddWithoutValidation(key, value);
        }
        if (_session?.DeviceId is { } device && !req.Headers.Contains("X-Device-Id"))
        {
            req.Headers.TryAddWithoutValidation("X-Device-Id", device);
        }
        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        try
        {
            return (resp.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
        }
        catch (JsonException) when (!resp.IsSuccessStatusCode)
        {
            return (resp.StatusCode, null);
        }
    }

    /// <summary>Meralco's own words for a refusal, without anything that could identify the account.</summary>
    internal static string? Reason(JsonNode? body)
    {
        string[] keys = ["msg", "message", "error", "error_code", "code", "detail", "description"];
        var words = Json.Objects(body).SelectMany(o => keys.Select(k => Json.Text(o[k]))).OfType<string>().Distinct()
            .Select(t => PrivateRegex().Replace(t, "***")).ToList();
        return words.Count == 0 ? null : string.Join(" / ", words) is var all && all.Length > 200 ? all[..200] : string.Join(" / ", words);
    }

    // Emails, tokens and long numbers.
    [GeneratedRegex(@"\S+@\S+|[\w.-]{25,}|\d{5,}")]
    private static partial Regex PrivateRegex();

    internal static string Local(DateTimeOffset? t) => t?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "unknown";

    private static bool IsPdf(byte[] b) => b.AsSpan().StartsWith("%PDF"u8);

    private static byte[]? DecodeBase64(string value)
    {
        var b64 = value.StartsWith("data:", StringComparison.Ordinal) ? value[(value.IndexOf(',') + 1)..] : value;
        if (b64.Length < 100)
        {
            return null;
        }
        try
        {
            var bytes = Convert.FromBase64String(b64);
            return IsPdf(bytes) ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
