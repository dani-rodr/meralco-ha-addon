using System.Text.Json;
using System.Text.Json.Nodes;
using MeralcoBill.Config;
using MeralcoBill.HomeAssistant;
using MeralcoBill.Meralco;
using MeralcoBill.Shared;

namespace MeralcoBill.Polling;

/// <summary>Checks My Meralco on a schedule (or on request), and publishes what it finds.</summary>
public sealed class BillPoller(
    MeralcoApi api, AddonOptions options, HaClient ha, Func<string, string, CancellationToken, Task> publish,
    Func<byte[], CancellationToken, Task<BillPdf>> readPdf, string statePath, TimeProvider time, MeterTracker? meter = null, BillArchive? archive = null)
{
    private static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(30);
    // Meralco revokes a session that is left alone after its short access token ran out, although the refresh token
    // itself is good for 24 hours. So renew while the access token still works, like an open app does.
    private static readonly TimeSpan RenewBeforeExpiry = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan RetryRenewal = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryRefused = TimeSpan.FromHours(6);
    private static readonly TimeSpan PaymentRound = TimeSpan.FromHours(1);
    private static readonly TimeSpan MeterRound = TimeSpan.FromMinutes(5);
    private readonly Cronos.CronExpression _schedule = options.Schedule();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private JsonObject _saved = PrivateFile.ReadJson(statePath) ?? [];
    private bool? _signInNeeded;

    /// <summary>The values last published, for the add-on page.</summary>
    public JsonObject State => _saved["state"] as JsonObject ?? [];
    public JsonObject Charges => _saved["charges"] as JsonObject ?? [];
    public IReadOnlyList<Payment> Payments => Payment.Saved(_saved["payments"]);
    public decimal? Advance => Payment.Advance(Payments, Dates.Parse(Json.Text(State["bill_date"])), Json.Number(State["bill_amount"]));
    public string? Problem { get; private set; }
    public bool SignInNeeded => _signInNeeded == true;
    public DateTimeOffset? NextCheck { get; private set; }

    public void RefreshNow()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await PublishAsync(ct); // last known values, so a restart does not blank the sensors
        var scheduled = false;
        while (!ct.IsCancellationRequested)
        {
            var ok = await CheckAsync(ct, scheduled);
            scheduled |= ok; // the next check is a scheduled one, or a retry of this one
            var now = time.GetUtcNow();
            NextCheck = ok ? NextScheduled(now) : now + RetryAfterError;
            var renewAt = NextRenewal(now);
            var paymentsAt = now + PaymentRound;
            await TrackMeterAsync(ct);
            if (ok && archive is not null && !SignInNeeded)
            {
                await archive.SyncAsync(ct);
                await PublishAsync(ct); // with the bills it just read
            }
            while (NextCheck > time.GetUtcNow())
            {
                var left = NextCheck.Value - time.GetUtcNow();
                var wait = new[] { left, renewAt - time.GetUtcNow(), MeterRound }.Min();
                if (await _wake.WaitAsync(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, ct))
                {
                    scheduled = false;
                    break; // Refresh was pressed, or someone just signed in
                }
                if (time.GetUtcNow() >= renewAt && NextCheck > time.GetUtcNow())
                {
                    var renewed = await KeepSignedInAsync(ct);
                    renewAt = NextRenewal(time.GetUtcNow(), renewed);
                }
                if (time.GetUtcNow() >= paymentsAt && !SignInNeeded)
                {
                    paymentsAt = time.GetUtcNow() + PaymentRound;
                    await UpdatePaymentsAsync(ct);
                    await PublishAsync(ct);
                }
                await TrackMeterAsync(ct);
            }
        }
    }

    internal DateTimeOffset NextRenewal(DateTimeOffset now, bool lastWorked = true)
    {
        // An expired token here means there is no session, or Meralco refused it.
        if (Jwt.Expiry(api.Current?.AccessToken) is not { } expires || expires <= now)
        {
            return now + (lastWorked ? RetryRefused : RetryAfterError);
        }
        var early = expires - RenewBeforeExpiry;
        return lastWorked && early > now ? early : now + RetryRenewal;
    }

    private Task TrackMeterAsync(CancellationToken ct) => meter?.TickAsync(State, ct) ?? Task.CompletedTask;

    internal DateTimeOffset NextScheduled(DateTimeOffset now) => _schedule.GetNextOccurrence(now, time.LocalTimeZone) ?? now.AddDays(1);

    /// <summary>Renews the session between checks. Returns false when it failed in a way worth retrying soon.</summary>
    internal async Task<bool> KeepSignedInAsync(CancellationToken ct)
    {
        if (api.Current is not { CanRenew: true })
        {
            return true;
        }
        try
        {
            await api.RenewAsync(ct);
            if (State.Count > 0)
            {
                State["session_expires"] = Timestamp(Jwt.Expiry(api.Current?.RefreshToken));
                PrivateFile.WriteJson(statePath, _saved);
                await PublishAsync(ct);
            }
            return true;
        }
        catch (SignInNeededException e)
        {
            Problem = "Sign in to My Meralco to get your bill.";
            Log.Warn($"sign-in needed: {e.Message}");
            await SignInNeededAsync(true, ct);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or InvalidDataException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            Log.Warn($"could not renew the session, trying again soon: {e.Message}");
            return false;
        }
    }

    /// <summary>One check. Returns false when it failed in a way worth retrying soon.</summary>
    internal async Task<bool> CheckAsync(CancellationToken ct, bool scheduled = false)
    {
        try
        {
            await ReadAsync(scheduled, ct);
            Problem = null;
            await SignInNeededAsync(false, ct);
            return true;
        }
        catch (SignInNeededException e)
        {
            Problem = "Sign in to My Meralco to get your bill.";
            Log.Warn($"sign-in needed: {e.Message}");
            await SignInNeededAsync(true, ct);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or InvalidDataException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            Problem = $"The last check failed: {e.Message}";
            Log.Warn($"check failed, trying again in {RetryAfterError.TotalMinutes:0} minutes: {e.Message}");
            return false;
        }
    }

    private async Task ReadAsync(bool scheduled, CancellationToken ct)
    {
        var list = await api.BillListAsync(ct);
        var summary = BillSummary.From(list, options.ServiceId) ?? throw new InvalidDataException(options.ServiceId.Length > 0
            ? "the service_id in the options was not found on this account"
            : $"no account in the bill/list answer: {Json.Shape(list)}");

        var state = (JsonObject)State.DeepClone();
        var charges = (JsonObject)Charges.DeepClone();
        state["amount_due"] = summary.AmountDue;
        if (summary.DueDate is not null)
        {
            state["due_date"] = Iso(summary.DueDate);
        }

        await UpdatePaymentsAsync(ct);
        IReadOnlyList<MonthUse> history = [];
        if (await ConsumptionAsync(summary, ct) is { } use)
        {
            history = use.History;
            state["daily_consumption"] = use.DailyKwh;
            state["daily_cost"] = use.DailyCost;
            state["monthly_consumption"] = use.MonthlyKwh;
            state["consumption"] = use.CurrentKwh ?? state["consumption"]?.DeepClone();
        }

        var pdfId = Json.Text(_saved["pdf_id"]);
        BillPdf? newBill = null;
        decimal? advance = null;
        var reader = Json.Number(_saved["pdf_reader"]);
        if (summary.Latest is { } latest && (latest.PdfId != pdfId || reader != BillPdfReader.Version))
        {
            try
            {
                var bill = await readPdf(await api.BillPdfAsync(latest.PdfId, ct), ct);
                var problems = bill.Problems();
                if (problems.Count > 0)
                {
                    Log.Warn($"the bill PDF was only partly understood: {string.Join("; ", problems)}");
                }
                // Seen from the bill before this one.
                advance = Payment.Advance(Payments, Dates.Parse(Json.Text(state["bill_date"])), Json.Number(state["bill_amount"]), bill.BillDate);
                Apply(bill, state);
                charges = bill.ChargesJson();
                if (latest.PdfId != pdfId)
                {
                    // On the very first run nobody knows when the current bill appeared.
                    newBill = pdfId is null ? null : bill;
                    state["bill_first_seen"] = newBill is null ? null : Timestamp(time.GetUtcNow());
                    state["posting_delay"] = newBill is not null && bill.PeriodEnd is { } read
                        ? DateOnly.FromDateTime(time.GetLocalNow().DateTime).DayNumber - read.DayNumber : null;
                }
                pdfId = latest.PdfId;
                reader = BillPdfReader.Version;
            }
            catch (Exception e) when (e is InvalidDataException or HttpRequestException or System.ComponentModel.Win32Exception)
            {
                Log.Warn($"could not read the bill PDF, trying again at the next check: {e.Message}");
            }
        }

        state["last_update"] = Timestamp(time.GetUtcNow());
        state["session_expires"] = Timestamp(Jwt.Expiry(api.Current?.RefreshToken));
        var today = DateOnly.FromDateTime(time.GetLocalNow().DateTime);
        var remindedOn = Json.Text(_saved["reminded_on"]);
        var tellNewBill = newBill is not null && options.NotifyNewBill;
        var remind = !tellNewBill && scheduled && options.NotifyUnpaid && summary.AmountDue > 0 && remindedOn != Iso(today);
        if (tellNewBill || remind)
        {
            remindedOn = Iso(today);
        }
        _saved = new JsonObject
        {
            ["pdf_id"] = pdfId,
            ["pdf_reader"] = reader,
            ["reminded_on"] = remindedOn,
            ["state"] = state,
            ["charges"] = charges,
            ["payments"] = _saved["payments"]?.DeepClone(),
        };
        PrivateFile.WriteJson(statePath, _saved);
        await PublishAsync(ct);
        Log.Info("bill data updated");
        archive?.Update(BillEntry.List(summary.Files, history), summary.ServiceId);

        if (tellNewBill)
        {
            await ha.PushAsync("New Meralco bill", NewBillText(newBill!, advance), "meralco-bill", ct);
        }
        else if (remind)
        {
            await ha.PushAsync("Meralco bill unpaid", UnpaidText(summary.AmountDue!.Value, Dates.Parse(Json.Text(state["due_date"])), today), "meralco-bill", ct);
        }
    }

    /// <summary>Reads the Payment History and tells the owner about payments that were not in it before. A failure waits for the next round.</summary>
    internal async Task UpdatePaymentsAsync(CancellationToken ct)
    {
        try
        {
            var payments = Payment.List(await api.PaymentsAsync(ct));
            var known = _saved["payments"] is null ? null : Payments.Select(p => p.Id).ToHashSet();
            if (payments.Count == 0)
            {
                return;
            }
            _saved["payments"] = new JsonArray([.. payments.Select(p => (JsonNode?)p.ToJson())]);
            PrivateFile.WriteJson(statePath, _saved);
            foreach (var p in payments.Where(p => known?.Contains(p.Id) == false && options.NotifyPayment))
            {
                await ha.PushAsync("Meralco received your payment", $"₱{p.Amount:N2}, paid on {p.PaidOn:MMM d}.", $"meralco-payment-{p.Id}", ct);
            }
        }
        catch (Exception e) when (e is HttpRequestException or InvalidDataException or JsonException or SignInNeededException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            Log.Warn($"could not read the payment history: {e.Message}");
        }
    }

    internal static string NewBillText(BillPdf b, decimal? advance = null) =>
        $"₱{b.AmountToPay:N2} due {b.DueDate:MMM d}. {b.ConsumptionKwh:0.##} kWh at ₱{b.RatePerKwh:N2}/kWh."
        + (b.AppliedCredits > 0 ? $" ₱{b.AppliedCredits:N2} in credits was taken off." : "")
        // No sum here: Meralco may use part of a payment for an older balance, so the credits can be a bit less.
        + (advance is null ? "" : b.AppliedCredits > 0 ? $" You had paid ₱{advance:N2} in advance." : $" The ₱{advance:N2} you paid in advance is not on it.");

    internal static string UnpaidText(decimal amount, DateOnly? due, DateOnly today) => $"₱{amount:N2} " + (due?.DayNumber - today.DayNumber) switch
    {
        null => "is unpaid.",
        0 => "is due today.",
        1 => "is due tomorrow.",
        > 1 and var days => $"is due in {days} days ({due:MMM d}).",
        _ => $"was due on {due:MMM d}.",
    };

    /// <summary>The app's code does not say which id this endpoint takes, so try the service number, then the account number.</summary>
    private async Task<Consumption?> ConsumptionAsync(BillSummary summary, CancellationToken ct)
    {
        foreach (var id in new[] { summary.ServiceId, summary.AccountNumber }.OfType<string>())
        {
            try
            {
                if (Consumption.From(await api.ConsumptionAsync(id, ct)) is { } use)
                {
                    return use;
                }
            }
            catch (HttpRequestException e) when (e.StatusCode is { } s && (int)s is >= 400 and < 500)
            {
            }
        }
        Log.Warn("no consumption figures from My Meralco this time");
        return null;
    }

    private static void Apply(BillPdf b, JsonObject state)
    {
        foreach (var (name, value) in b.Values().Where(v => v.Key != "due_date" || v.Value is not null).ToList())
        {
            state[name] = value?.DeepClone();
        }
    }

    private static string? Timestamp(DateTimeOffset? t) => t?.ToString("yyyy-MM-ddTHH:mm:sszzz");

    private static string? Iso(DateOnly? d) => d?.ToString("yyyy-MM-dd");

    private async Task PublishAsync(CancellationToken ct)
    {
        if (State.Count > 0)
        {
            var state = (JsonObject)State.DeepClone();
            if (Payments is [var last, ..])
            {
                state["last_payment"] = last.Amount;
                state["last_payment_date"] = Iso(last.PaidOn);
            }
            await publish("state", state.ToJsonString(), ct);
            await publish("charges", Charges.ToJsonString(), ct);
            if (archive is not null)
            {
                await publish("bills", new JsonObject { ["bills"] = archive.Periods() }.ToJsonString(), ct);
            }
        }
    }

    private async Task SignInNeededAsync(bool needed, CancellationToken ct)
    {
        await publish("sign_in_needed", needed ? "ON" : "OFF", ct);
        if (_signInNeeded == needed)
        {
            return;
        }
        _signInNeeded = needed;
        await (needed ? ha.SignInNeededAsync(ct) : ha.SignInOkAsync(ct));
    }
}
