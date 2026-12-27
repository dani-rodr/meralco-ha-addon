using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeralcoBill.Shared;

namespace MeralcoBill.Meralco;

/// <summary>A My Meralco sign-in: short-lived access token, the refresh token that renews it, and how to renew.</summary>
public sealed record Session(
    string AccessToken,
    string? RefreshToken,
    string? DeviceId,
    Uri? RenewUrl,
    IReadOnlyDictionary<string, string> Headers)
{
    public bool CanRenew => RefreshToken is not null && RenewUrl is not null;
}

/// <summary>Keeps the session in the data dir (0600).</summary>
public sealed class SessionStore(string path)
{
    public Session? Load()
    {
        if (PrivateFile.ReadJson(path) is not { } o || Json.Text(o["access"]) is not { } access)
        {
            return null;
        }
        var headers = (o["headers"] as JsonObject ?? []).ToDictionary(p => p.Key, p => Json.Text(p.Value) ?? "");
        return new Session(access, Json.Text(o["refresh"]), Json.Text(o["device_id"]),
            Json.Text(o["renew_url"]) is { } u ? new Uri(u) : null, headers);
    }

    public void Save(Session s) => PrivateFile.WriteJson(path, new JsonObject
    {
        ["access"] = s.AccessToken,
        ["refresh"] = s.RefreshToken,
        ["device_id"] = s.DeviceId,
        ["renew_url"] = s.RenewUrl?.ToString(),
        ["headers"] = new JsonObject(s.Headers.Select(h => KeyValuePair.Create(h.Key, (JsonNode?)h.Value))),
    });

    public void Clear() => File.Delete(path);
}

/// <summary>Reads (never verifies) the claims of a JWT, to tell access from refresh tokens and see when they expire.</summary>
public static class Jwt
{
    public static JsonObject? Claims(string? token)
    {
        var parts = token?.Split('.');
        if (parts is not { Length: 3 })
        {
            return null;
        }
        try
        {
            var b64 = parts[1].Replace('-', '+').Replace('_', '/');
            return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64.PadRight((b64.Length + 3) / 4 * 4, '=')))) as JsonObject;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }

    public static DateTimeOffset? Expiry(string? token) =>
        Json.Number(Claims(token)?["exp"]) is { } exp ? DateTimeOffset.FromUnixTimeSeconds((long)exp) : null;

    public static bool IsRefresh(string? token) =>
        Json.Text(Claims(token)?["type"] ?? Claims(token)?["token_type"] ?? Claims(token)?["token_use"]) == "refresh";
}

/// <summary>Finds an access/refresh token pair anywhere in an API answer.</summary>
public static class TokenFinder
{
    public static (string? Access, string? Refresh) Find(JsonNode? body)
    {
        string? access = null, refresh = null;
        foreach (var o in Json.Objects(body))
        {
            access ??= Token(o["access"]) ?? Token(o["access_token"]);
            refresh ??= Token(o["refresh"]) ?? Token(o["refresh_token"]);
        }
        return (access, refresh);
    }

    private static string? Token(JsonNode? n) => Json.Text(n) is { Length: >= 20 } s && !s.Contains(' ') ? s : null;
}
