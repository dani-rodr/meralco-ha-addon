using System.Text.Json;
using System.Text.Json.Nodes;
using MeralcoBill.Meralco;
using MeralcoBill.Shared;

namespace MeralcoBill.Login;

/// <summary>
/// Works out the session from the My Meralco app's own API traffic: tokens from the sign-in answer, the device id and
/// app headers from its requests, and the renewal URL from the first request that carries the refresh token.
/// </summary>
public sealed class SessionCapture(Uri apiBase)
{
    private sealed record Seen(Uri Url, string Method, string? Bearer)
    {
        public int Status { get; set; }
    }

    private readonly Dictionary<string, Seen> _requests = [];
    private readonly Dictionary<string, string> _headers = [];
    private string? _access;
    private string? _refresh;
    private string? _deviceId;
    private Uri? _renewUrl;

    /// <summary>A bill request worked with the user's token: the sign-in, OTP included, is complete.</summary>
    public bool SignedIn { get; private set; }

    public bool IsApi(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && apiBase.IsBaseOf(u);

    public Session? Session => _access is null ? null : new Session(_access, _refresh, _deviceId, _renewUrl, new Dictionary<string, string>(_headers));

    public void OnRequest(string id, string url, string method, IEnumerable<KeyValuePair<string, string>> headers)
    {
        if (!IsApi(url) || method == "OPTIONS")
        {
            return;
        }
        string? bearer = null;
        foreach (var (name, value) in headers)
        {
            if (name.Equals("authorization", StringComparison.OrdinalIgnoreCase))
            {
                bearer = value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? value[7..].Trim() : null;
            }
            else if (name.Equals("x-device-id", StringComparison.OrdinalIgnoreCase))
            {
                _deviceId = value;
            }
            else if (IsAppHeader(name))
            {
                _headers[name] = value;
            }
        }
        _requests[id] = new Seen(new Uri(url), method, bearer);
        if (bearer is null)
        {
            return;
        }
        if (bearer == _refresh || Jwt.IsRefresh(bearer))
        {
            _refresh = bearer;
        }
        else
        {
            _access = bearer;
        }
    }

    public void OnResponse(string id, int status)
    {
        if (_requests.TryGetValue(id, out var seen))
        {
            seen.Status = status;
        }
    }

    /// <summary>True when the finished request's body is worth reading.</summary>
    public bool WantsBody(string id) => _requests.TryGetValue(id, out var seen) && seen.Status is >= 200 and < 300;

    public void OnBody(string id, string body)
    {
        if (!_requests.Remove(id, out var seen))
        {
            return;
        }
        if (seen.Method == "GET" && seen.Bearer is not null && seen.Bearer == _refresh)
        {
            _renewUrl = seen.Url; // only now: the answer may carry a new refresh token, and the old one is dead
        }
        try
        {
            var (access, refresh) = TokenFinder.Find(JsonNode.Parse(body));
            _access = access ?? _access;
            _refresh = refresh ?? _refresh;
        }
        catch (JsonException)
        {
        }
        if (seen.Bearer is not null && seen.Url.AbsolutePath.Contains("/bill/", StringComparison.Ordinal))
        {
            SignedIn = true;
        }
    }

    // App-Version and the like; not per-request ids.
    private static bool IsAppHeader(string name)
    {
        var n = name.ToLowerInvariant();
        return (n.StartsWith("x-", StringComparison.Ordinal) || n.StartsWith("app-", StringComparison.Ordinal))
            && !n.Contains("correlation") && !n.Contains("request") && !n.Contains("trace") && !n.Contains("client-data");
    }
}
