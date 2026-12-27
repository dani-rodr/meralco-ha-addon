using System.Net;
using System.Text.Json.Nodes;
using MeralcoBill.Login;
using MeralcoBill.Meralco;
using Microsoft.Extensions.Time.Testing;

namespace MeralcoBill.Tests;

public class SessionTests
{
    private static readonly string Renewed = Helpers.Token("access", Helpers.Now.AddHours(1), 2);

    private static (MeralcoApi Api, FakeHttp Http, SessionStore Store) Make(Session session, Func<HttpRequestMessage, (HttpStatusCode, string)> answer)
    {
        var store = new SessionStore(Helpers.TempFile("session.json"));
        store.Save(session);
        var http = new FakeHttp(answer);
        return (new MeralcoApi(new HttpClient(http), Helpers.Api, store, new FakeTimeProvider(Helpers.Now)), http, store);
    }

    [Fact]
    public async Task Renews_an_expired_session_and_saves_the_new_refresh_token()
    {
        var rotated = Helpers.Token("refresh", Helpers.Now.AddDays(60), 2);
        var session = Helpers.Session(Helpers.Now.AddMinutes(-5));
        var (api, http, store) = Make(session, r => r.RequestUri!.AbsolutePath.EndsWith("/token/renew")
            ? (HttpStatusCode.OK, new JsonObject { ["access"] = Renewed, ["refresh"] = rotated }.ToJsonString())
            : (HttpStatusCode.OK, "{}"));
        await api.BillListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["/production/token/renew", "/production/bill/list"], http.Requests.Select(r => r.RequestUri!.AbsolutePath));
        Assert.Equal(session.RefreshToken, http.Requests[0].Headers.Authorization!.Parameter);
        Assert.Equal(Renewed, http.Requests[1].Headers.Authorization!.Parameter);
        Assert.All(http.Requests, r => Assert.Equal(("device-1", "1.2.3", HttpMethod.Get), (r.Headers.GetValues("X-Device-Id").Single(), r.Headers.GetValues("App-Version").Single(), r.Method)));
        Assert.Equal((Renewed, rotated), (store.Load()!.AccessToken, store.Load()!.RefreshToken));
    }

    [Fact]
    public async Task Renews_once_when_the_api_says_401()
    {
        var calls = 0;
        var (api, http, _) = Make(Helpers.Session(Helpers.Now.AddHours(1)), r => r.RequestUri!.AbsolutePath.EndsWith("/renew")
            ? (HttpStatusCode.OK, new JsonObject { ["access_token"] = Renewed }.ToJsonString())
            : ++calls == 1 ? (HttpStatusCode.Unauthorized, """{"msg":"Token has expired"}""") : (HttpStatusCode.OK, "{}"));
        await api.BillListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, http.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, typeof(SignInNeededException))]
    [InlineData(HttpStatusCode.UnprocessableEntity, typeof(SignInNeededException))]
    [InlineData(HttpStatusCode.BadGateway, typeof(HttpRequestException))]
    public async Task Asks_for_a_sign_in_only_when_renewal_is_refused(HttpStatusCode status, Type expected)
    {
        var (api, _, store) = Make(Helpers.Session(Helpers.Now.AddMinutes(-5)), _ => (status, "{}"));
        Assert.IsType(expected, await Record.ExceptionAsync(() => api.BillListAsync(TestContext.Current.CancellationToken)));
        Assert.NotNull(store.Load());
    }

    [Fact]
    public async Task Asks_for_a_sign_in_when_the_refusal_comes_with_http_200()
    {
        var (api, _, _) = Make(Helpers.Session(Helpers.Now.AddMinutes(-5)), _ => (HttpStatusCode.OK, """{"msg":"Invalid refresh-token","traceid":"x"}"""));
        await Assert.ThrowsAsync<SignInNeededException>(() => api.BillListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Never_sends_the_token_to_another_host()
    {
        var (api, http, _) = Make(Helpers.Session(Helpers.Now.AddMinutes(-5), new Uri("https://evil.example/renew")), _ => (HttpStatusCode.OK, "{}"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.BillListAsync(TestContext.Current.CancellationToken));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Downloads_a_linked_pdf_without_the_token()
    {
        var (api, http, _) = Make(Helpers.Session(Helpers.Now.AddHours(1)), r => r.RequestUri!.Host == "files.example"
            ? (HttpStatusCode.OK, "%PDF-1.4") : (HttpStatusCode.OK, """{"result":"https://files.example/bill.pdf?sig=x"}"""));
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(await api.BillPdfAsync("id", TestContext.Current.CancellationToken)));
        Assert.Null(http.Requests[1].Headers.Authorization);
    }

    [Fact]
    public async Task Accepts_a_base64_pdf()
    {
        var pdf = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("%PDF-1.4" + new string('x', 200)));
        var (api, _, _) = Make(Helpers.Session(Helpers.Now.AddHours(1)), _ => (HttpStatusCode.OK, new JsonObject { ["result"] = pdf }.ToJsonString()));
        Assert.Equal(208, (await api.BillPdfAsync("id", TestContext.Current.CancellationToken)).Length);
    }

    [Fact]
    public void Learns_the_session_from_the_apps_own_traffic()
    {
        var c = new SessionCapture(Helpers.Api);
        var (access, refresh) = (Helpers.Token("access", Helpers.Now), Helpers.Token("refresh", Helpers.Now));
        void Call(string id, string path, string? bearer, string body, string method = "GET")
        {
            c.OnRequest(id, new Uri(Helpers.Api, path).ToString(), method, new Dictionary<string, string>
            {
                ["Authorization"] = bearer is null ? "" : $"Bearer {bearer}",
                ["x-device-id"] = "dev",
                ["App-Version"] = "9",
                ["X-Correlation-Id"] = id,
            });
            c.OnResponse(id, 200);
            c.OnBody(id, body);
        }

        c.OnRequest("g", "https://accounts.google.com/signin", "POST", new Dictionary<string, string> { ["Authorization"] = "Bearer google" });
        Assert.Null(c.Session);
        Call("1", "login", null, new JsonObject { ["user"] = new JsonObject { ["access"] = access, ["refresh"] = refresh, ["device_verified"] = false } }.ToJsonString(), "POST");
        Assert.False(c.SignedIn); // the OTP is still to come
        Call("2", "bill/list", access, "{}");
        Assert.True(c.SignedIn);
        Assert.False(c.Session!.CanRenew);
        c.OnRequest("early", new Uri(Helpers.Api, "some/renewal").ToString(), "GET", new Dictionary<string, string> { ["Authorization"] = $"Bearer {refresh}" });
        Assert.False(c.Session!.CanRenew); // wait for the answer: it may replace the refresh token
        Call("3", "some/renewal", refresh, new JsonObject { ["access"] = Helpers.Token("access", Helpers.Now, 7) }.ToJsonString());

        var s = c.Session!;
        Assert.True(s.CanRenew);
        Assert.Equal("/production/some/renewal", s.RenewUrl!.AbsolutePath);
        Assert.Equal((Helpers.Token("access", Helpers.Now, 7), refresh, "dev"), (s.AccessToken, s.RefreshToken, s.DeviceId));
        Assert.Equal("App-Version", Assert.Single(s.Headers).Key);
    }

    [Fact]
    public void Refusal_reasons_never_contain_account_details()
    {
        var body = System.Text.Json.Nodes.JsonNode.Parse("""{"error":{"message":"Session of juan@example.com for 1234567890 was replaced","code":"E401"},"traceid":"abc"}""");
        Assert.Equal("Session of *** for *** was replaced / E401", MeralcoApi.Reason(body));
        Assert.Null(MeralcoApi.Reason(null));
    }
}
