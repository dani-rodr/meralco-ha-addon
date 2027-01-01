using System.Text.Json.Nodes;
using MeralcoBill.Meralco;
using MeralcoBill.Polling;
using MeralcoBill.Shared;

namespace MeralcoBill.Tests;

public class BillTests
{
    private static BillPdf Fixture() => BillPdfReader.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "bill-bbox.html")));

    [Fact]
    public void Reads_every_value_from_the_bill()
    {
        var b = Fixture();
        Assert.Equal((new DateOnly(2026, 3, 13), new DateOnly(2026, 4, 12)), (b.PeriodStart, b.PeriodEnd));
        Assert.Equal(new DateOnly(2026, 4, 15), b.BillDate);
        Assert.Equal(new DateOnly(2026, 4, 26), b.DueDate);
        Assert.Equal(new DateOnly(2026, 5, 12), b.NextReadingDate);
        Assert.Equal((8250m, 8000m, 250m), (b.CurrentReading, b.PreviousReading, b.ConsumptionKwh));
        Assert.Equal((12.50m, 1125.00m), (b.RatePerKwh, b.AmountToPay));
        Assert.Equal(11, b.Charges.Count);
        Assert.Equal((2000m, 3125.00m), (b.AppliedCredits, b.ElectricityCost));
        Assert.Empty(b.Problems());
    }

    [Fact]
    public void Tells_the_bill_date_from_the_period_printed_right_before_it()
    {
        static string Word(string text, int x, int y) => $"""<word xMin="{x}" yMin="{y}" xMax="{x + 19}" yMax="{y + 8}">{text}</word>""";
        var values = "13 Mar 2026 to 12 Apr 2026 15 Apr 2026".Split(' ').Select((w, i) => Word(w, 40 + (i * 20), 20));
        var b = BillPdfReader.Parse($"""<page width="595" height="842">{Word("Billing", 40, 5)}{Word("Period", 60, 5)}{Word("Bill", 180, 5)}{Word("Date", 200, 5)}{string.Concat(values)}""");
        Assert.Equal((new DateOnly(2026, 3, 13), new DateOnly(2026, 4, 12), new DateOnly(2026, 4, 15)), (b.PeriodStart, b.PeriodEnd, b.BillDate));
    }

    private static string FixtureHtml(string from, string to)
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "bill-bbox.html"));
        Assert.Contains(from, html);
        return html.Replace(from, to, StringComparison.Ordinal);
    }

    [Fact]
    public void Reads_a_bill_issued_on_the_last_day_of_its_period()
    {
        static string Word(string text, int x, int y) => $"""<word xMin="{x}" yMin="{y}" xMax="{x + 19}" yMax="{y + 8}">{text}</word>""";
        var values = "13 Mar 2026 to 12 Apr 2026 12 Apr 2026".Split(' ').Select((w, i) => Word(w, 40 + (i * 20), 20));
        var b = BillPdfReader.Parse($"""<page width="595" height="842">{Word("Billing", 40, 5)}{Word("Period", 60, 5)}{Word("Bill", 180, 5)}{Word("Date", 200, 5)}{string.Concat(values)}""");
        Assert.Equal((new DateOnly(2026, 3, 13), new DateOnly(2026, 4, 12)), (b.PeriodStart, b.BillDate));
    }

    [Fact]
    public void Takes_a_charge_it_does_not_know_when_that_explains_the_total()
    {
        var b = BillPdfReader.Parse(FixtureHtml(">Lifeline<", ">Rebate<"));
        Assert.Equal(4.95m, b.Charges["rebate"]);
        Assert.Empty(b.Problems());

        // The same line with a wrong amount explains nothing, so it is only named.
        b = BillPdfReader.Parse(FixtureHtml(">Lifeline<", ">Rebate<").Replace(">4.95<", ">9.95<", StringComparison.Ordinal));
        Assert.DoesNotContain("rebate", b.Charges.Keys);
        Assert.Contains("off by 4.95 from the period total, unknown lines: rebate", Assert.Single(b.Problems()));
    }

    [Fact]
    public void Counts_a_subsidies_subtotal_and_a_doubled_amount_once()
    {
        // Senior Citizen 0.05 + Lifeline 4.95 = Subsidies 5.00, and GEA-All shows the FIT-All amount again.
        var html = FixtureHtml("</body>", """<word xMin="330" yMin="700" xMax="370" yMax="707">Subsidies</word><word xMin="550" yMin="700" xMax="575" yMax="707">5.00</word></body>""")
            .Replace(">10.00<", ">50.00<", StringComparison.Ordinal).Replace(">1,125.00<", ">1,115.00<", StringComparison.Ordinal);
        var b = BillPdfReader.Parse(html);
        Assert.Equal(50m, b.Charges["fit_all"]);
        Assert.DoesNotContain("subsidies", b.Charges.Keys);
        Assert.DoesNotContain("gea_all", b.Charges.Keys);
        Assert.Equal(1115m, b.PeriodCharges);
        Assert.Empty(b.Problems());
    }

    [Fact]
    public void Says_so_when_the_numbers_do_not_add_up()
    {
        var b = Fixture();
        Assert.Contains("charges", Assert.Single((b with { PeriodCharges = 1m }).Problems()));
        Assert.Contains("meter", Assert.Single((b with { CurrentReading = 9000m }).Problems()));
        Assert.NotEmpty(BillPdfReader.Parse("<html></html>").Problems());
    }

    [Theory]
    [InlineData("₱ 1,234.50", 1234.50)]
    [InlineData("- 2,000.00", -2000.00)]
    [InlineData("9.9999", null)]
    public void Reads_amounts(string text, double? expected) => Assert.Equal((decimal?)expected, BillPdfReader.Amount(text));

    private static JsonNode List(string files) => JsonNode.Parse($$"""
        {"result":[{"cxe_can":"1234567890","amount":"1,125.00","due_date":"2026-04-26","pdf_list":[
          {"cxe_sin":"111111111111","show_past_bill":true,"sin_pdf":[{{files}}]},
          {"cxe_sin":"222222222222","sin_pdf":[{"Month":"Jan","Year":"2026","pdf_id":"other"}]}]}]}
        """)!;

    [Fact]
    public void Picks_the_newest_bill_and_prefers_a_replacement()
    {
        var s = BillSummary.From(List("""
            {"Month":"Dec","Year":"2025","pdf_id":"old"},
            {"Month":"May","Year":2026,"pdf_id":"first","is_replacement_bill":false},
            {"Month":"May","Year":2026,"pdf_id":"fixed","is_replacement_bill":true},
            {"Month":"Jun","Year":2026,"pdf_id":"deposit","is_bill_deposit":true}
            """), "")!;
        Assert.Equal("fixed", s.Latest!.PdfId);
        Assert.Equal((1125.00m, new DateOnly(2026, 4, 26), "111111111111"), (s.AmountDue, s.DueDate, s.ServiceId));
    }

    [Fact]
    public void Follows_the_chosen_service()
    {
        Assert.Equal("other", BillSummary.From(List(""), "222222222222")!.Latest!.PdfId);
        Assert.Null(BillSummary.From(List(""), "333333333333"));
    }

    [Fact]
    public void Logged_shapes_never_contain_values()
    {
        var shape = Json.Shape(List("""{"Month":"May","pdf_id":"secret-id"}"""));
        Assert.Contains("cxe_can: string", shape);
        Assert.DoesNotContain("1234567890", shape);
        Assert.DoesNotContain("secret-id", shape);
    }

    [Fact]
    public void Lists_bills_newest_first_with_their_usage()
    {
        BillFile[] files = [new("a", 2025, 12, false), new("b", 2026, 2, false), new("c", 2026, 2, true), new("a", 2025, 12, false)];
        var use = Consumption.From(JsonNode.Parse("""
            {"result":{"current_consumption":"250","annual_bills":[{"year":"2026","data":[{"bill_month":"Feb","bill_year":"2026","bill_usage":250,"total_amount":1125.5}]}]}}
            """))!;
        var bills = BillEntry.List(files, use.History);
        Assert.Equal(["c", "b", "a"], bills.Select(b => b.PdfId));
        Assert.Equal((250m, 1125.5m, (decimal?)null), (bills[0].Kwh, bills[0].Amount, bills[2].Kwh));
        Assert.Equal(bills[0], BillEntry.From(bills[0].ToJson()));
        Assert.DoesNotContain(bills, b => b.Key.Contains(b.PdfId, StringComparison.Ordinal) && b.Key.Length < 16);
    }

    /// <summary>Meralco with some bills, of which "gone" always fails, and a list of paid bills in pages.</summary>
    private static (BillArchive Archive, MeralcoApi Api, FakeHttp Http, string Dir) Archive(params string[] paidPages)
    {
        var pdf = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("%PDF" + new string('x', 200)));
        var http = new FakeHttp(r => r.RequestUri!.AbsolutePath switch
        {
            "/production/bill/pdf/gone" => (System.Net.HttpStatusCode.NotFound, "{}"),
            "/production/bill/sin/111/paid" => paidPages.Length == 0 ? (System.Net.HttpStatusCode.NotFound, "{}")
                : (System.Net.HttpStatusCode.OK, $$"""{"result":[{{paidPages.ElementAtOrDefault(int.Parse(System.Web.HttpUtility.ParseQueryString(r.RequestUri.Query)["offset"]!) / 20)}}]}"""),
            _ => (System.Net.HttpStatusCode.OK, $$"""{"result":"{{pdf}}"}"""),
        });
        var store = new SessionStore(Helpers.TempFile("session.json"));
        store.Save(Helpers.Session(Helpers.Now.AddDays(1)));
        var api = new MeralcoApi(new HttpClient(http), Helpers.Api, store, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Helpers.Now));
        var dir = Helpers.TempFile("bills");
        return (new BillArchive(api, dir, ReadPdf) { Pause = TimeSpan.Zero }, api, http, dir);
    }

    private static Task<BillPdf> ReadPdf(byte[] pdf, CancellationToken ct) => Task.FromResult(Fixture());

    private static BillEntry Entry(string id, int month) => new(id, 2026, month, false, 100m + month, null);

    private static int Downloads(FakeHttp http) => http.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("/pdf/", StringComparison.Ordinal));

    [Fact]
    public async Task Saves_every_bill_and_keeps_them_after_meralco_drops_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var (archive, api, http, dir) = Archive();
        archive.Update([Entry("c", 3), Entry("../../evil", 2), Entry("gone", 1)], "111");
        await archive.SyncAsync(ct);
        Assert.Equal([true, true, false], archive.Bills.Select(archive.IsSaved));
        Assert.Equal(3, Directory.GetFiles(dir).Length); // two bills and the index
        Assert.Equal((1125m, 2000m), ((decimal)archive.Details(archive.Bills[0])!["values"]!["bill_amount"]!, (decimal)archive.Details(archive.Bills[0])!["charges"]!["generation"]!));
        Assert.Null(archive.Details(archive.Bills[2]));

        archive.Update([Entry("d", 4) with { Kwh = null }, Entry("c", 3) with { Kwh = null }], "111");
        await api.SignOutAsync(ct);
        archive = new BillArchive(api, dir, ReadPdf); // a restart
        Assert.Equal(["d", "c", "../../evil"], archive.Bills.Select(b => b.PdfId));
        Assert.NotNull(archive.Details(archive.Bills[1]));
        Assert.Equal(103m, archive.Bills[1].Kwh); // Meralco's usage history only goes back so far
        await archive.FileAsync(archive.Bills[2], ct);
        Assert.Equal(3, Downloads(http));
        await Assert.ThrowsAsync<SignInNeededException>(() => archive.FileAsync(archive.Bills[0], ct));
    }

    [Fact]
    public async Task Lists_the_billing_periods_oldest_first_and_one_per_period()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, api, _, dir) = Archive();
        var reads = 0;
        var archive = new BillArchive(api, dir, (_, _) => Task.FromResult(Fixture() with
        {
            PeriodStart = new DateOnly(2026, 3 - reads, 13),
            PeriodEnd = new DateOnly(2026, 4 - reads++, 12),
        }))
        { Pause = TimeSpan.Zero };
        Assert.Empty(archive.Periods());
        archive.Update([Entry("c", 4), Entry("b", 3)], "111");
        await archive.SyncAsync(ct);

        var periods = archive.Periods();
        Assert.Equal(["2026-02-13", "2026-03-13"], periods.Select(p => (string)p!["start"]!));
        Assert.Equal(("2026-04-12", 250m, 3125m), ((string)periods[1]!["end"]!, (decimal)periods[1]!["kwh"]!, (decimal)periods[1]!["cost"]!));

        await archive.DeleteAsync(archive.Bills[0]);
        Assert.Equal("2026-03-12", (string)Assert.Single(archive.Periods())!["end"]!);
    }

    [Fact]
    public async Task A_deleted_bill_stays_deleted_until_asked_for()
    {
        var ct = TestContext.Current.CancellationToken;
        var (archive, _, http, _) = Archive();
        archive.Update([Entry("b", 2), Entry("a", 1)], "111");
        await archive.SyncAsync(ct);
        var (b, a) = (archive.Bills[0], archive.Bills[1]);

        await archive.DeleteAsync(b);
        archive.Update([Entry("b", 2)], "111");
        await archive.SyncAsync(ct);
        Assert.Equal(["a"], archive.Bills.Select(x => x.PdfId));
        Assert.Equal(["b"], archive.Deleted.Select(x => x.PdfId));
        Assert.Equal(2, Downloads(http));

        archive.Restore(b);
        await archive.SyncAsync(ct);
        Assert.True(archive.IsSaved(b));

        await archive.DeleteAsync(a); // Meralco no longer has this one
        Assert.False(archive.IsSaved(a));
        Assert.Empty(archive.Deleted);
    }

    [Fact]
    public async Task Finds_older_paid_bills_once()
    {
        var ct = TestContext.Current.CancellationToken;
        static string Paid(string id, string month, int year) => $$"""{"pdf_id":"{{id}}","Month":"{{month}}","Year":{{year}}}""";
        var (archive, _, http, _) = Archive(Paid("other-id-same-month", "Jan", 2026), $"{Paid("o1", "Nov", 2025)},{Paid("o2", "Oct", 2025)}", "");
        archive.Update([Entry("a", 1)], "111");
        await archive.SyncAsync(ct);
        archive.Update([Entry("a", 1)], "111");
        await archive.SyncAsync(ct);
        Assert.Equal(["a", "o1", "o2"], archive.Bills.Select(b => b.PdfId));
        Assert.All(archive.Bills, b => Assert.True(archive.IsSaved(b)));
        Assert.Equal(3, http.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/paid", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(4000, 4500, "₱4,000.00 in credits was taken off. You had paid ₱4,500.00 in advance.")]
    [InlineData(0, 4500, "The ₱4,500.00 you paid in advance is not on it.")]
    public void New_bill_text_mentions_money_paid_in_advance(int credits, int advance, string end) =>
        Assert.EndsWith(end, BillPoller.NewBillText(new BillPdf { DueDate = new DateOnly(2026, 4, 26), Charges = new Dictionary<string, decimal> { ["applied_credits"] = -credits } }, advance));
}
