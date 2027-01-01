using System.Text.Json.Nodes;
using MeralcoBill.Meralco;
using MeralcoBill.Shared;

namespace MeralcoBill.Polling;

/// <summary>Money paid before there was a bill for it. Left is the part no bill has used yet.</summary>
public sealed record AdvancePayment(string Id, decimal Amount, DateOnly PaidOn, decimal Left, bool Received, string? UsedOn);

/// <summary>
/// Payments in advance, entered by the owner, because Meralco's app data lists no payments. Meralco shows one in two ways:
/// the amount due may go below zero, and the next bill takes it off as Applied Credits.
/// </summary>
public sealed class AdvancePayments(string path)
{
    private const int Kept = 24;
    private readonly Lock _lock = new();
    private List<AdvancePayment>? _all;

    /// <summary>Newest first.</summary>
    public IReadOnlyList<AdvancePayment> All
    {
        get
        {
            lock (_lock)
            {
                return [.. Load().OrderByDescending(p => p.PaidOn)];
            }
        }
    }

    public decimal Left => All.Sum(p => p.Left);

    public void Add(decimal amount, DateOnly paidOn) =>
        Save([.. All, new AdvancePayment(Guid.NewGuid().ToString("N")[..12], amount, paidOn, amount, false, null)]);

    public void Remove(string id) => Save([.. All.Where(p => p.Id != id)]);

    /// <summary>What to tell the owner when Meralco shows a credit balance, or null.</summary>
    public string? OnAmountDue(decimal? amountDue)
    {
        if (amountDue is not < 0 || !All.Any(p => p.Left > 0 && !p.Received))
        {
            return null;
        }
        Save([.. All.Select(p => p.Left > 0 ? p with { Received = true } : p)]);
        return $"Meralco shows a credit balance of ₱{-amountDue:N2}.";
    }

    /// <summary>Takes a new bill's credits off the payments made before it, oldest first. Returns what to tell the owner, or null.</summary>
    public string? OnBill(BillPdf bill)
    {
        var all = All.OrderBy(p => p.PaidOn).ToList();
        bool Counts(AdvancePayment p) => p.Left > 0 && (bill.BillDate is null || p.PaidOn <= bill.BillDate);
        if (!all.Any(Counts) || bill.Charges.Count == 0)
        {
            return null;
        }
        var month = $"{bill.BillDate ?? bill.PeriodEnd:MMMM yyyy}";
        var covered = bill.AmountToPay == 0;
        decimal credits = bill.AppliedCredits, used = 0, left = 0;
        for (var i = 0; i < all.Count; i++)
        {
            if (!Counts(all[i]))
            {
                continue;
            }
            var take = Math.Min(all[i].Left, credits);
            (credits, used, left) = (credits - take, used + take, left + all[i].Left - take);
            all[i] = all[i] with { Left = all[i].Left - take, Received = all[i].Received || take > 0 && (covered || take == all[i].Left), UsedOn = take > 0 ? month : all[i].UsedOn };
        }
        Save(all);
        var text = used > 0 ? $"₱{used:N2} of it was taken off the {month} bill." : $"The {month} bill does not show it.";
        return left == 0 ? text
            : covered && used > 0 ? $"{text} ₱{left:N2} should be left for the next one."
            : $"{text} ₱{left:N2} is missing, although the bill is not fully covered. Payments made just before a bill may show on the next one.";
    }

    public static JsonObject ToJson(AdvancePayment p) => new()
    {
        ["id"] = p.Id,
        ["amount"] = p.Amount,
        ["paid_on"] = p.PaidOn.ToString("yyyy-MM-dd"),
        ["left"] = p.Left,
        ["received"] = p.Received,
        ["used_on"] = p.UsedOn,
    };

    private List<AdvancePayment> Load() => _all ??=
    [
        .. (PrivateFile.ReadJson(path)?["payments"] as JsonArray ?? []).OfType<JsonObject>().Select(o =>
            Json.Text(o["id"]) is { } id && Json.Number(o["amount"]) is { } amount && Dates.Parse(Json.Text(o["paid_on"])) is { } day && Json.Number(o["left"]) is { } left
                ? new AdvancePayment(id, amount, day, left, Json.Flag(o["received"]), Json.Text(o["used_on"])) : null).OfType<AdvancePayment>(),
    ];

    private void Save(List<AdvancePayment> all)
    {
        lock (_lock)
        {
            // Used-up payments are only kept as a short history.
            var done = all.Where(p => p.Left == 0).OrderByDescending(p => p.PaidOn).Skip(Kept).Select(p => p.Id).ToHashSet();
            _all = [.. all.Where(p => !done.Contains(p.Id))];
            PrivateFile.WriteJson(path, new JsonObject { ["payments"] = new JsonArray([.. _all.Select(p => (JsonNode?)ToJson(p))]) });
        }
    }
}
