using System.Net;
using System.Text.Json.Nodes;
using MeralcoBill.Config;
using MeralcoBill.HomeAssistant;
using MeralcoBill.Meralco;
using MeralcoBill.Polling;
using Microsoft.Extensions.Time.Testing;

namespace MeralcoBill.Tests;

public class PaymentTests
{
    private static string Line(string id, string day, string amount) =>
        $$"""{"bill_amount":"{{amount}}","convenience_fee":"0.00","payment_amount":"{{amount}}","payment_date":"{{day}}","payment_mode":"Online","payment_office":null,"payment_status":"Posted","ref_number":"{{id}}"}""";

    private static IReadOnlyList<Payment> Parse(params string[] lines) => Payment.List(JsonNode.Parse($$"""{"result":[{{string.Join(",", lines)}}]}"""));

    [Fact]
    public void Reads_the_history_newest_first()
    {
        var all = Parse(Line("A", "2026-04-17", "125.50"), Line("B", "2026-04-28", "4,500.00"));
        Assert.Equal(new Payment("B", new DateOnly(2026, 4, 28), 4500m, 0m, "Online", "Posted"), all[0]);
        Assert.Equal(all, Payment.Saved(new JsonArray([.. all.Select(p => (JsonNode?)p.ToJson())])));
    }

    [Fact]
    public void Advance_is_what_the_bill_did_not_ask_for()
    {
        var all = Parse(Line("A", "2026-04-10", "4000"), Line("B", "2026-04-17", "125.50"), Line("C", "2026-04-28", "4500"));
        var bill = new DateOnly(2026, 4, 15);
        Assert.Equal(4500m, Payment.Advance(all, bill, 125.50m));
        Assert.Null(Payment.Advance(all, bill, 125.50m, until: new DateOnly(2026, 4, 20)));
        Assert.Null(Payment.Advance(all, null, 0));
    }

    [Fact]
    public async Task Tells_about_a_payment_once_and_not_about_old_ones()
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = Line("A", "2026-04-17", "125.50");
        var http = new FakeHttp(r => (HttpStatusCode.OK, r.RequestUri!.AbsolutePath == "/production/payment/transactions" ? $$"""{"result":[{{lines}}]}""" : "{}"));
        var client = new HttpClient(http);
        var time = new FakeTimeProvider(Helpers.Now);
        var store = new SessionStore(Helpers.TempFile("session.json"));
        store.Save(Helpers.Session(Helpers.Now.AddDays(20)));
        var options = new AddonOptions { NotifyService = "phone" };
        var poller = new BillPoller(new MeralcoApi(client, Helpers.Api, store, time), options,
            new HaClient(client, new Runtime(".", "http://ha.test", "token", false, Helpers.Api, Helpers.Api), options),
            (_, _, _) => Task.CompletedTask, (_, _) => Task.FromResult(new BillPdf()), Helpers.TempFile("state.json"), time);
        int Pushes() => http.Requests.Count(r => r.RequestUri!.AbsolutePath == "/api/services/notify/phone");

        await poller.UpdatePaymentsAsync(ct);
        Assert.Equal(0, Pushes());
        lines += "," + Line("B", "2026-04-28", "4500");
        await poller.UpdatePaymentsAsync(ct);
        await poller.UpdatePaymentsAsync(ct);
        Assert.Equal(1, Pushes());
    }

    [Theory]
    [InlineData("payment/url")]
    [InlineData("payment/transactions/../url")]
    [InlineData("login/refresh")]
    public async Task Debug_lookup_refuses_anything_but_known_lists(string path) =>
        await Assert.ThrowsAsync<ArgumentException>(() => new MeralcoApi(new HttpClient(), Helpers.Api, new SessionStore(Helpers.TempFile("s.json")), TimeProvider.System)
            .ShapeAsync(path, TestContext.Current.CancellationToken));
}
