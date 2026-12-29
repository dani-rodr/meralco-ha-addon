using System.Globalization;
using System.Text.Json.Nodes;
using MeralcoBill.Shared;

namespace MeralcoBill.Meralco;

/// <summary>What the bill PDF says. Anything that could not be read is null.</summary>
public sealed record BillPdf
{
    public DateOnly? PeriodStart { get; init; }
    public DateOnly? PeriodEnd { get; init; }
    public DateOnly? BillDate { get; init; }
    public DateOnly? DueDate { get; init; }
    public DateOnly? NextReadingDate { get; init; }
    public decimal? CurrentReading { get; init; }
    public decimal? PreviousReading { get; init; }
    public decimal? ConsumptionKwh { get; init; }
    public decimal? RatePerKwh { get; init; }
    public decimal? AmountToPay { get; init; }
    public decimal? PeriodCharges { get; init; }
    public IReadOnlyDictionary<string, decimal> Charges { get; init; } = new Dictionary<string, decimal>();

    /// <summary>Names of printed charge lines that were left out because they did not explain the total.</summary>
    public IReadOnlyList<string> OtherLines { get; init; } = [];

    /// <summary>Credits taken off this bill, as a positive number.</summary>
    public decimal AppliedCredits => -Charges.GetValueOrDefault("applied_credits");

    /// <summary>What the electricity cost before credits.</summary>
    public decimal? ElectricityCost => Charges.Count == 0 ? null : Charges.Where(c => c.Key != "applied_credits").Sum(c => c.Value);

    /// <summary>The values under the names used on MQTT and on the page.</summary>
    public JsonObject Values() => new()
    {
        ["bill_amount"] = AmountToPay,
        ["electricity_cost"] = ElectricityCost,
        ["applied_credits"] = Charges.Count == 0 ? null : AppliedCredits,
        ["consumption"] = ConsumptionKwh,
        ["rate"] = RatePerKwh,
        ["meter_reading"] = CurrentReading,
        ["previous_reading"] = PreviousReading,
        ["bill_date"] = BillDate?.ToString("yyyy-MM-dd"),
        ["due_date"] = DueDate?.ToString("yyyy-MM-dd"),
        ["period_start"] = PeriodStart?.ToString("yyyy-MM-dd"),
        ["period_end"] = PeriodEnd?.ToString("yyyy-MM-dd"),
        ["next_reading_date"] = NextReadingDate?.ToString("yyyy-MM-dd"),
    };

    public JsonObject ChargesJson() => new(Charges.Select(c => KeyValuePair.Create(c.Key, (JsonNode?)c.Value)));

    /// <summary>Things that do not add up; empty when the reading can be trusted.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (AmountToPay is null || ConsumptionKwh is null || DueDate is null || Charges.Count == 0)
        {
            problems.Add("some of amount, kWh, due date or charges were not found");
        }
        if (BillDate is null)
        {
            problems.Add("the bill date was not found");
        }
        if (PeriodCharges is { } total && Charges.Count > 0 && Math.Abs(Charges.Values.Sum() - total) > 0.05m)
        {
            problems.Add($"the charges are off by {total - Charges.Values.Sum():0.00} from the period total{(OtherLines.Count > 0 ? $", unknown lines: {string.Join(", ", OtherLines)}" : "")}");
        }
        if (CurrentReading is { } cur && PreviousReading is { } prev && ConsumptionKwh is { } kwh && Math.Abs(cur - prev - kwh) > 1)
        {
            problems.Add("the meter readings do not match the consumption");
        }
        return problems;
    }
}

public sealed record BillFile(string PdfId, int Year, int Month, bool Replacement);

/// <summary>What `bill/list` says about one service.</summary>
public sealed record BillSummary(string? AccountNumber, string? ServiceId, decimal? AmountDue, DateOnly? DueDate, IReadOnlyList<BillFile> Files)
{
    /// <summary>The newest bill. A replacement wins over the bill it replaces.</summary>
    public BillFile? Latest => Files.OrderByDescending(f => (f.Year, f.Month)).ThenByDescending(f => f.Replacement).FirstOrDefault();

    public static BillSummary? From(JsonNode? list, string wantedServiceId)
    {
        foreach (var account in Json.Objects(list).Where(o => o.ContainsKey("cxe_can")))
        {
            var services = Json.Objects(account).Where(o => o.ContainsKey("cxe_sin")).ToList();
            var service = wantedServiceId.Length == 0
                ? services.FirstOrDefault()
                : services.FirstOrDefault(s => Json.Text(s["cxe_sin"]) == wantedServiceId);
            if (service is null && wantedServiceId.Length > 0)
            {
                continue;
            }
            var files = Json.Objects(service ?? account)
                .Where(o => !Json.Flag(o["is_bill_deposit"]) && !Json.Flag(o["is_service_irregularity"]))
                .Select(ToFile).OfType<BillFile>().ToList();
            return new BillSummary(Json.Text(account["cxe_can"]), Json.Text(service?["cxe_sin"]),
                Json.Number(account["amount"]), Dates.Parse(Json.Text(account["due_date"])), files);
        }
        return null;
    }

    /// <summary>Every bill PDF mentioned anywhere in an answer.</summary>
    public static IReadOnlyList<BillFile> AllFiles(JsonNode? answer) => [.. Json.Objects(answer).Select(ToFile).OfType<BillFile>().DistinctBy(f => f.PdfId)];

    private static BillFile? ToFile(JsonObject o) =>
        Json.Text(o["pdf_id"]) is { } id && Json.Number(o["Year"] ?? o["year"]) is { } year && Dates.Month(Json.Text(o["Month"] ?? o["month"])) is { } month
            ? new BillFile(id, (int)year, month, Json.Flag(o["is_replacement_bill"]))
            : null;
}

/// <summary>One month in the dashboard's usage history.</summary>
public sealed record MonthUse(int Year, int Month, decimal? Kwh, decimal? Amount);

/// <summary>What `bill/consumption/{id}` says (the dashboard's figures).</summary>
public sealed record Consumption(decimal? CurrentKwh, string? Comparison, decimal? DailyKwh, decimal? DailyCost, decimal? MonthlyKwh)
{
    public IReadOnlyList<MonthUse> History { get; init; } = [];

    public static Consumption? From(JsonNode? node) =>
        Json.Objects(node).FirstOrDefault(o => o.ContainsKey("current_consumption") || o.ContainsKey("annual_bills")) is { } o
            ? new Consumption(Json.Number(o["current_consumption"]), Json.Text(o["current_comparison"]),
                Json.Number(o["daily_consumption"]), Json.Number(o["daily_cost"]), Json.Number(o["monthly_consumption"]))
            {
                History = [.. Json.Objects(o["annual_bills"]).Select(ToMonth).OfType<MonthUse>()],
            }
            : null;

    private static MonthUse? ToMonth(JsonObject o) =>
        Json.Number(o["bill_year"]) is { } year && Dates.Month(Json.Text(o["bill_month"])) is { } month
            ? new MonthUse((int)year, month, Json.Number(o["bill_usage"]), Json.Number(o["total_amount"])) : null;
}

public static class Dates
{
    private static readonly string[] Formats =
        ["d MMM yyyy", "dd MMM yyyy", "yyyy-MM-dd", "MM/dd/yyyy", "MMM d, yyyy", "MMMM d, yyyy", "d MMMM yyyy", "yyyyMMdd", "yyyy/MM/dd"];

    public static DateOnly? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return null;
        }
        if (DateOnly.TryParseExact(s.Trim(), Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            return d;
        }
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? DateOnly.FromDateTime(t.DateTime) : null;
    }

    public static int? Month(string? s)
    {
        if (int.TryParse(s, out var n))
        {
            return n is >= 1 and <= 12 ? n : null;
        }
        return s is { Length: >= 3 } && DateTime.TryParseExact(s[..3], "MMM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.Month : null;
    }
}
