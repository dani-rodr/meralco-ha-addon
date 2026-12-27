using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MeralcoBill.Meralco;

namespace MeralcoBill.Tests;

internal static class Helpers
{
    public static readonly Uri Api = new("https://api.example.test/production/");
    public static readonly DateTimeOffset Now = new(2026, 4, 20, 0, 0, 0, TimeSpan.Zero);

    public static string Token(string type, DateTimeOffset expires, int n = 0)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("""{"alg":"none"}""")}.{B64(new JsonObject { ["type"] = type, ["exp"] = expires.ToUnixTimeSeconds(), ["n"] = n }.ToJsonString())}.sig";
    }

    public static string TempFile(string name) => Path.Combine(Directory.CreateTempSubdirectory("meralco-test-").FullName, name);

    public static string RepoFile(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "repository.yaml")))
            {
                return File.ReadAllText(Path.Combine(dir.FullName, name));
            }
        }
        throw new FileNotFoundException(name);
    }

    public static Session Session(DateTimeOffset accessExpires, Uri? renew = null) =>
        new(Token("access", accessExpires), Token("refresh", Now.AddDays(30)), "device-1", renew ?? new Uri(Api, "token/renew"), new Dictionary<string, string> { ["App-Version"] = "1.2.3" });
}

internal sealed class FakeHttp(Func<HttpRequestMessage, (HttpStatusCode, string)> answer) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        var (status, body) = answer(request);
        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }
}
