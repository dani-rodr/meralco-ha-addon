using System.Text.Json.Nodes;
using MeralcoBill.Shared;

namespace MeralcoBill.Meralco;

/// <summary>One line of the app's Payment History. Amount is what went to the account; a payment channel may have charged a fee on top.</summary>
public sealed record Payment(string Id, DateOnly PaidOn, decimal Amount, decimal? Fee, string? Method, string? Status)
{
    /// <summary>Newest first.</summary>
    public static IReadOnlyList<Payment> List(JsonNode? answer) =>
        [.. Json.Objects(answer).Where(o => o.ContainsKey("payment_date")).Select(Read).OfType<Payment>().DistinctBy(p => p.Id).OrderByDescending(p => p.PaidOn)];

    private static Payment? Read(JsonObject o) =>
        Dates.Parse(Json.Text(o["payment_date"])) is { } day && (Json.Number(o["bill_amount"]) ?? Json.Number(o["payment_amount"])) is > 0 and var amount
            ? new Payment(Json.Text(o["ref_number"]) ?? $"{day:yyyyMMdd}-{amount}", day, amount, Json.Number(o["convenience_fee"]),
                Json.Text(o["payment_office"]) ?? Json.Text(o["payment_mode"]), Json.Text(o["payment_status"])) : null;

    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["paid_on"] = PaidOn.ToString("yyyy-MM-dd"),
        ["amount"] = Amount,
        ["fee"] = Fee,
        ["method"] = Method,
        ["status"] = Status,
    };

    public static IReadOnlyList<Payment> Saved(JsonNode? saved) =>
        [.. (saved as JsonArray ?? []).OfType<JsonObject>().Select(o => new Payment(Json.Text(o["id"]) ?? "", Dates.Parse(Json.Text(o["paid_on"])) ?? default,
            Json.Number(o["amount"]) ?? 0, Json.Number(o["fee"]), Json.Text(o["method"]), Json.Text(o["status"])))];

    /// <summary>What was paid since a bill beyond what that bill asked for, so money for the next one. Null when there is none.</summary>
    public static decimal? Advance(IEnumerable<Payment> payments, DateOnly? billDate, decimal? billAmount, DateOnly? until = null) =>
        billDate is { } from && payments.Where(p => p.PaidOn > from && (until is null || p.PaidOn <= until)).Sum(p => p.Amount) - (billAmount ?? 0) is > 0 and var extra ? extra : null;
}
