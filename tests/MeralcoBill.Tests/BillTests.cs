using System.Text.Json.Nodes;
using MeralcoBill.Meralco;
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

    [Fact]
    public async Task Downloads_a_bill_once_and_opens_it_again_while_signed_out()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("%PDF" + new string('x', 200)));
        var http = new FakeHttp(_ => (System.Net.HttpStatusCode.OK, $$"""{"result":"{{pdf}}"}"""));
        var store = new SessionStore(Helpers.TempFile("session.json"));
        store.Save(Helpers.Session(Helpers.Now.AddDays(1)));
        var api = new MeralcoApi(new HttpClient(http), Helpers.Api, store, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Helpers.Now));
        var archive = new BillArchive(api, Helpers.TempFile("bills"));
        var bill = new BillEntry("../../evil", 2026, 4, false, null, null);

        var path = await archive.FileAsync(bill, ct);
        Assert.Equal($"{bill.Key}.pdf", Path.GetFileName(path));
        await api.SignOutAsync(ct);
        Assert.Equal(path, await archive.FileAsync(bill, ct));
        Assert.Single(http.Requests);

        await archive.ClearAsync();
        Assert.False(File.Exists(path));
        await Assert.ThrowsAsync<SignInNeededException>(() => archive.FileAsync(bill, ct));
    }
}
