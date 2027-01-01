using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MeralcoBill.Config;
using MeralcoBill.HomeAssistant;
using MeralcoBill.Meralco;
using MeralcoBill.Mqtt;
using MeralcoBill.Polling;
using Microsoft.Extensions.Time.Testing;

namespace MeralcoBill.Tests;

public class AddonTests
{
    [Fact]
    public void Options_match_config_yaml()
    {
        var yaml = Helpers.RepoFile("config.yaml");
        string[] Keys(string section) => [.. Regex.Matches(Regex.Match(yaml, $@"^{section}:\n((?:  .*\n?)+)", RegexOptions.Multiline).Groups[1].Value, @"^  (\w+):\s*(.*)$", RegexOptions.Multiline).Select(m => m.Groups[1].Value)];
        Assert.Equal(AddonOptions.Keys, Keys("options"));
        Assert.Equal(AddonOptions.Keys, Keys("schema"));
        var defaults = Regex.Matches(yaml[yaml.IndexOf("\noptions:", StringComparison.Ordinal)..yaml.IndexOf("\nschema:", StringComparison.Ordinal)], @"^  (\w+):\s*""?(.*?)""?$", RegexOptions.Multiline).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        Assert.Equal(new AddonOptions(), AddonOptions.From(k => defaults[k]));
    }

    [Fact]
    public void Version_is_the_same_everywhere()
    {
        var version = Regex.Match(Helpers.RepoFile("config.yaml"), @"^version: ""(.+)""", RegexOptions.Multiline).Groups[1].Value;
        Assert.Contains($"<Version>{version}</Version>", Helpers.RepoFile("Directory.Build.props"));
        Assert.Contains($"## {version}\n", Helpers.RepoFile("CHANGELOG.md"));
    }

    [Fact]
    public void Discovery_ids_are_unique()
    {
        var all = Discovery.All("meralco_bill", "1").ToList();
        Assert.Equal(all.Count, all.Select(d => d.Topic).Distinct().Count());
        Assert.Equal(all.Count, all.Select(d => (string)d.Payload["unique_id"]!).Distinct().Count());
        // Home Assistant only accepts these state classes for these device classes.
        Assert.All(all.Where(d => (string?)d.Payload["device_class"] == "monetary"), d => Assert.Contains((string?)d.Payload["state_class"], new[] { null, "total" }));
    }

    [Fact]
    public async Task A_check_publishes_the_bill_and_reads_each_pdf_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var http = new FakeHttp(r => (HttpStatusCode.OK, r.RequestUri!.AbsolutePath switch
        {
            "/production/bill/list" => """{"result":[{"cxe_can":"1234567890","amount":0,"pdf_list":[{"cxe_sin":"111111111111","sin_pdf":[{"Month":"Apr","Year":2026,"pdf_id":"p1"}]}]}]}""",
            "/production/bill/consumption/111111111111" => """{"result":{"current_consumption":250,"daily_consumption":8.1,"daily_cost":"100.5","monthly_consumption":240}}""",
            "/production/bill/pdf/p1" => $$"""{"result":"{{Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("%PDF" + new string('x', 200)))}}"}""",
            "/production/token/renew" => $$"""{"access":"{{Helpers.Token("access", Helpers.Now.AddHours(1), 2)}}","refresh":"{{Helpers.Token("refresh", Helpers.Now.AddDays(40), 2)}}"}""",
            _ => "{}",
        }));
        var store = new SessionStore(Helpers.TempFile("session.json"));
        store.Save(Helpers.Session(Helpers.Now.AddHours(1)));
        var client = new HttpClient(http);
        var time = new FakeTimeProvider(Helpers.Now);
        var published = new Dictionary<string, string>();
        var pdfs = 0;
        var fixture = BillPdfReader.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "bill-bbox.html")));
        var options = new AddonOptions();
        var statePath = Helpers.TempFile("state.json");
        BillPoller Poller() => new(new MeralcoApi(client, Helpers.Api, store, time), options,
            new HaClient(client, new Runtime(".", null, null, false, Helpers.Api, Helpers.Api), options),
            (topic, payload, _) => { published[topic] = payload; return Task.CompletedTask; },
            (_, _) => { pdfs++; return Task.FromResult(fixture); }, statePath, time);
        var poller = Poller();

        Assert.True(await poller.CheckAsync(ct));
        await poller.CheckAsync(ct);

        Assert.Equal(1, pdfs);
        var state = JsonNode.Parse(published["state"])!;
        Assert.Equal((0m, 1125.00m, 3125.00m, 2000m), ((decimal)state["amount_due"]!, (decimal)state["bill_amount"]!, (decimal)state["electricity_cost"]!, (decimal)state["applied_credits"]!));
        Assert.Equal(("2026-04-26", 250m, 100.5m), ((string)state["due_date"]!, (decimal)state["consumption"]!, (decimal)state["daily_cost"]!));
        Assert.Equal(2000m, (decimal)JsonNode.Parse(published["charges"])!["generation"]!);
        Assert.Equal("OFF", published["sign_in_needed"]);
        Assert.DoesNotContain("1234567890", string.Concat(published.Values));

        // A renewal between checks moves the published expiry.
        Assert.True(await poller.KeepSignedInAsync(ct));
        Assert.Equal(Helpers.Now.AddDays(40), DateTimeOffset.Parse((string)JsonNode.Parse(published["state"])!["session_expires"]!));

        // An update to the PDF reader reads the same bill again, without calling it a new one.
        var saved = JsonNode.Parse(File.ReadAllText(statePath))!;
        saved.AsObject().Remove("pdf_reader");
        File.WriteAllText(statePath, saved.ToJsonString());
        await Poller().CheckAsync(ct);
        Assert.Equal(2, pdfs);
        Assert.Null(JsonNode.Parse(published["state"])!["bill_first_seen"]);
    }

    [Theory]
    [InlineData("0 9 * * *", "2026-04-21T01:00:00Z")]
    [InlineData("0 8,18 12-20 * *", "2026-04-20T10:00:00Z")]
    [InlineData("0 8 12-19 * *", "2026-05-12T00:00:00Z")]
    [InlineData("nonsense", "2026-04-21T01:00:00Z")]
    public void Follows_the_cron_schedule_in_local_time(string cron, string next)
    {
        var time = new FakeTimeProvider(Helpers.Now.AddHours(2)); // 10:00 on April 20 in Manila
        time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("PH", TimeSpan.FromHours(8), "PH", "PH"));
        var options = new AddonOptions { CheckSchedule = cron };
        var client = new HttpClient();
        var poller = new BillPoller(new MeralcoApi(client, Helpers.Api, new SessionStore(Helpers.TempFile("s.json")), time), options,
            new HaClient(client, new Runtime(".", null, null, false, Helpers.Api, Helpers.Api), options),
            (_, _, _) => Task.CompletedTask, (_, _) => Task.FromResult(new BillPdf()), Helpers.TempFile("state.json"), time);
        Assert.Equal(DateTimeOffset.Parse(next), poller.NextScheduled(time.GetUtcNow()));
    }

    [Theory]
    [InlineData(15, true, 11)] // before the access token runs out
    [InlineData(15, false, 1)] // failed, but there is still time
    [InlineData(3, true, 1)] // a restart just before it runs out
    [InlineData(-1, false, 30)] // Meralco cannot be reached
    [InlineData(-1, true, 360)] // refused: only a sign-in helps
    public void Renews_while_the_access_token_still_works(int validFor, bool lastWorked, int next)
    {
        var time = new FakeTimeProvider(Helpers.Now);
        var store = new SessionStore(Helpers.TempFile("s.json"));
        store.Save(Helpers.Session(Helpers.Now.AddMinutes(validFor)));
        var (client, options) = (new HttpClient(), new AddonOptions());
        var poller = new BillPoller(new MeralcoApi(client, Helpers.Api, store, time), options,
            new HaClient(client, new Runtime(".", null, null, false, Helpers.Api, Helpers.Api), options),
            (_, _, _) => Task.CompletedTask, (_, _) => Task.FromResult(new BillPdf()), Helpers.TempFile("state.json"), time);
        Assert.Equal(Helpers.Now.AddMinutes(next), poller.NextRenewal(Helpers.Now, lastWorked));
    }

    [Fact]
    public void New_bill_message_is_readable() => Assert.Equal(
        "₱900.50 due Apr 26. 250 kWh at ₱12.50/kWh. ₱2,000.00 in credits was taken off.",
        BillPoller.NewBillText(new BillPdf { AmountToPay = 900.5m, DueDate = new DateOnly(2026, 4, 26), ConsumptionKwh = 250, RatePerKwh = 12.5m, Charges = new Dictionary<string, decimal> { ["applied_credits"] = -2000m } }));

    [Theory]
    [InlineData("2026-04-26", "₱1,125.00 is due in 6 days (Apr 26).")]
    [InlineData("2026-04-21", "₱1,125.00 is due tomorrow.")]
    [InlineData("2026-04-20", "₱1,125.00 is due today.")]
    [InlineData("2026-04-18", "₱1,125.00 was due on Apr 18.")]
    [InlineData(null, "₱1,125.00 is unpaid.")]
    public void Unpaid_reminder_is_readable(string? due, string text) =>
        Assert.Equal(text, BillPoller.UnpaidText(1125m, Dates.Parse(due), new DateOnly(2026, 4, 20)));

    [Fact]
    public async Task Reminds_once_a_day_on_scheduled_checks_until_paid()
    {
        var ct = TestContext.Current.CancellationToken;
        var amount = 1125;
        var pdf = "p1";
        var http = new FakeHttp(r => (HttpStatusCode.OK, r.RequestUri!.AbsolutePath switch
        {
            "/production/bill/list" => $$"""{"result":[{"cxe_can":"1234567890","amount":{{amount}},"pdf_list":[{"cxe_sin":"111111111111","sin_pdf":[{"Month":"Apr","Year":2026,"pdf_id":"{{pdf}}"}]}]}]}""",
            "/production/bill/pdf/p1" or "/production/bill/pdf/p2" => $$"""{"result":"{{Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("%PDF" + new string('x', 200)))}}"}""",
            _ => "{}",
        }));
        var client = new HttpClient(http);
        var time = new FakeTimeProvider(Helpers.Now);
        var store = new SessionStore(Helpers.TempFile("session.json"));
        store.Save(Helpers.Session(Helpers.Now.AddDays(20)));
        var options = new AddonOptions { NotifyService = "phone" };
        var poller = new BillPoller(new MeralcoApi(client, Helpers.Api, store, time), options,
            new HaClient(client, new Runtime(".", "http://ha.test", "token", false, Helpers.Api, Helpers.Api), options),
            (_, _, _) => Task.CompletedTask, (_, _) => Task.FromResult(new BillPdf { DueDate = new DateOnly(2026, 4, 26) }), Helpers.TempFile("state.json"), time);
        int Pushes() => http.Requests.Count(r => r.RequestUri!.AbsolutePath == "/api/services/notify/phone");

        await poller.CheckAsync(ct); // a restart or Refresh stays quiet
        Assert.Equal(0, Pushes());
        await poller.CheckAsync(ct, scheduled: true);
        await poller.CheckAsync(ct, scheduled: true);
        Assert.Equal(1, Pushes());

        time.Advance(TimeSpan.FromDays(1));
        await poller.CheckAsync(ct, scheduled: true);
        Assert.Equal(2, Pushes());

        time.Advance(TimeSpan.FromDays(1));
        pdf = "p2"; // the new bill message already says it, so no reminder that day
        await poller.CheckAsync(ct, scheduled: true);
        await poller.CheckAsync(ct, scheduled: true);
        Assert.Equal(3, Pushes());

        time.Advance(TimeSpan.FromDays(1));
        amount = 0;
        await poller.CheckAsync(ct, scheduled: true);
        Assert.Equal(3, Pushes());

        amount = -500; // a payment in advance that Meralco shows as a credit balance
        await poller.CheckAsync(ct, scheduled: true);
        await poller.CheckAsync(ct, scheduled: true);
        Assert.Equal(4, Pushes());
    }
}
