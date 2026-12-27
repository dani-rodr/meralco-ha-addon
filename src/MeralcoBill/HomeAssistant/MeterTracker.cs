using System.Text.Json.Nodes;
using MeralcoBill.Config;
using MeralcoBill.Meralco;
using MeralcoBill.Shared;

namespace MeralcoBill.HomeAssistant;

/// <summary>
/// Keeps the owner's own meter estimate (energy total + offset) in step with Meralco. On the reading day it copies the
/// estimate at noon into the last reading helper; when the bill arrives it corrects that, the offset and the unmeasured watts.
/// </summary>
public sealed class MeterTracker(HaClient ha, AddonOptions options, string statePath, TimeProvider time)
{
    /// <summary>A bigger step is not drift but a missed reading day or a broken sensor.</summary>
    private const decimal MaxOffsetStep = 50, MaxWattsStep = 100, MinWattsStep = 2;
    // The hour the meter was read shifts one bill by several kWh. Across bills only the first and last reading matter.
    private const int MinBills = 2, MaxBills = 3;
    // Hourly statistics are written a few minutes after the hour.
    private static readonly TimeSpan StatisticsDelay = TimeSpan.FromMinutes(10);
    private readonly JsonObject _saved = PrivateFile.ReadJson(statePath) ?? [];
    private bool _saidMissing;

    /// <summary>One round. Anything that could not be done is tried again on the next one.</summary>
    public async Task TickAsync(JsonObject bill, CancellationToken ct)
    {
        if (!options.TrackMeter || Day(bill["period_end"]) is not { } lastRead || Day(bill["next_reading_date"]) is not { } nextRead || nextRead <= lastRead)
        {
            return;
        }
        var readingDay = LatestReadingDay(nextRead, time.GetUtcNow() - StatisticsDelay);
        var snapshotDue = readingDay is not null && Day(_saved["snapshot"]?["day"]) != readingDay;
        // From the next reading day on, the helpers belong to a bill that is not here yet.
        var correctionDue = readingDay is null && Day(_saved["corrected_for"]) != lastRead;
        if (!snapshotDue && !correctionDue)
        {
            return;
        }
        if (await ha.NumberAsync(options.LastReadingEntity, ct) is not { } last || await ha.NumberAsync(options.OffsetEntity, ct) is not { } offset)
        {
            return;
        }
        if (!last.Exists || !offset.Exists)
        {
            if (!_saidMissing)
            {
                Log.Info("no meter helpers in Home Assistant, so there is no meter estimate to track");
                _saidMissing = true;
            }
            return;
        }
        if (last.Value is not { } lastValue || offset.Value is not { } offsetValue)
        {
            return; // Home Assistant is still starting
        }
        if (snapshotDue)
        {
            await SnapshotAsync(readingDay!.Value, offsetValue, ct);
        }
        else
        {
            await CorrectAsync(bill, lastRead, lastValue, offsetValue, ct);
        }
    }

    /// <summary>The newest reading day whose noon has passed; monthly from the last known one while the bill is late.</summary>
    internal DateOnly? LatestReadingDay(DateOnly nextRead, DateTimeOffset now)
    {
        DateOnly? day = null;
        for (var i = 0; Noon(nextRead.AddMonths(i)) <= now; i++)
        {
            day = nextRead.AddMonths(i);
        }
        return day;
    }

    private async Task SnapshotAsync(DateOnly day, decimal offset, CancellationToken ct)
    {
        if (await ha.EnergyAtAsync(Noon(day), [options.EnergyEntity], ct) is not { } energy || !energy.TryGetValue(options.EnergyEntity, out var total))
        {
            Log.Debug($"no statistics yet for {options.EnergyEntity} at noon on {day:yyyy-MM-dd}");
            return;
        }
        var reading = Math.Round(total + offset, 1);
        if (!await ha.SetNumberAsync(options.LastReadingEntity, reading, ct))
        {
            return;
        }
        _saved["snapshot"] = new JsonObject { ["day"] = Text(day), ["offset"] = offset };
        PrivateFile.WriteJson(statePath, _saved);
        Log.Info("meter reading day: took the estimate at noon");
    }

    private async Task CorrectAsync(JsonObject bill, DateOnly lastRead, decimal last, decimal offset, CancellationToken ct)
    {
        if (Json.Number(bill["meter_reading"]) is not { } billed || Json.Number(bill["previous_reading"]) is not { } previous || Day(bill["period_start"]) is not { } start)
        {
            return;
        }
        var readings = Remember((start.AddDays(-1), previous), (lastRead, billed));
        if (await ha.NumberAsync(options.UnmeasuredWattsEntity, ct) is not { } watts)
        {
            return;
        }
        var points = new List<MeterPoint>();
        foreach (var (day, reading) in readings)
        {
            if (await ha.EnergyAtAsync(Noon(day), [options.EnergyEntity, options.UnmeasuredEnergyEntity], ct) is not { } energy)
            {
                return;
            }
            if (energy.TryGetValue(options.EnergyEntity, out var total))
            {
                points.Add(new MeterPoint(Noon(day), reading, total, energy.TryGetValue(options.UnmeasuredEnergyEntity, out var u) ? u : null));
            }
        }

        var said = new List<string>();
        var drift = Math.Round(last - billed, 1);
        // Without our own snapshot, or with a changed offset since, the owner matched it to the meter by hand.
        var ours = Day(_saved["snapshot"]?["day"]) is { } taken && Math.Abs(taken.DayNumber - lastRead.DayNumber) <= 7 && Json.Number(_saved["snapshot"]?["offset"]) == offset;
        if (points.LastOrDefault(p => p.Noon == Noon(lastRead)) is { } now && ours && Math.Round(billed - now.Total, 1) is var newOffset && newOffset != offset)
        {
            if (Math.Abs(newOffset - offset) > MaxOffsetStep)
            {
                said.Add($"The offset would change by {Math.Abs(newOffset - offset):0.#} kWh, so it was left alone. Check your energy sensors.");
            }
            else if (!await ha.SetNumberAsync(options.OffsetEntity, newOffset, ct))
            {
                return;
            }
            else
            {
                said.Add($"Offset: {offset:0.#} to {newOffset:0.#}.");
            }
        }
        if (drift != 0)
        {
            if (!await ha.SetNumberAsync(options.LastReadingEntity, billed, ct))
            {
                return;
            }
            said.Insert(0, $"Meralco read {billed:N0}. Your estimate was {Math.Abs(drift):0.#} kWh too {(drift > 0 ? "high" : "low")}.");
        }
        if (watts.Value is { } oldWatts && UnmeasuredWatts(points) is { } estimate && Math.Abs(estimate.Watts - oldWatts) is var step && step >= MinWattsStep)
        {
            if (step > MaxWattsStep)
            {
                said.Add($"Your last {estimate.Bills} bills suggest {estimate.Watts:0} W unmeasured instead of {oldWatts:0} W. That is a big step, so it was left alone.");
            }
            else if (!await ha.SetNumberAsync(options.UnmeasuredWattsEntity, estimate.Watts, ct))
            {
                return;
            }
            else
            {
                said.Add($"Unmeasured power: {oldWatts:0} to {estimate.Watts:0} W, from your last {estimate.Bills} bills.");
            }
        }

        _saved["corrected_for"] = Text(lastRead);
        PrivateFile.WriteJson(statePath, _saved);
        if (said.Count > 0)
        {
            Log.Info("meter estimate corrected from the bill");
            await ha.PushAsync("Meter estimate updated", string.Join(' ', said), "meralco-meter", ct);
        }
    }

    /// <summary>The watts that make the sensors add up to what Meralco billed, over as many of the last bills as allowed.</summary>
    internal static (decimal Watts, int Bills)? UnmeasuredWatts(IReadOnlyList<MeterPoint> points)
    {
        var usable = points.Where(p => p.Unmeasured is not null).OrderBy(p => p.Noon).TakeLast(MaxBills + 1).ToList();
        if (usable.Count <= MinBills)
        {
            return null;
        }
        var (a, b) = (usable[0], usable[^1]);
        var measured = b.Total - a.Total - (b.Unmeasured!.Value - a.Unmeasured!.Value);
        if (b.Total < a.Total || b.Unmeasured < a.Unmeasured)
        {
            return null; // a sensor was reset in between
        }
        var watts = (b.Reading - a.Reading - measured) * 1000 / (decimal)(b.Noon - a.Noon).TotalHours;
        return (Math.Max(0, Math.Round(watts)), usable.Count - 1);
    }

    /// <summary>Adds the readings on this bill to the ones kept from earlier bills.</summary>
    private List<(DateOnly Day, decimal Reading)> Remember(params (DateOnly Day, decimal Reading)[] fromBill)
    {
        var all = (_saved["readings"] as JsonObject ?? []).Select(r => (Day: Dates.Parse(r.Key), Reading: Json.Number(r.Value)))
            .Where(r => r.Day is not null && r.Reading is not null).ToDictionary(r => r.Day!.Value, r => r.Reading!.Value);
        foreach (var (day, reading) in fromBill)
        {
            all[day] = reading;
        }
        var kept = all.OrderBy(r => r.Key).TakeLast(MaxBills + 1).Select(r => (r.Key, r.Value)).ToList();
        _saved["readings"] = new JsonObject(kept.Select(r => KeyValuePair.Create(Text(r.Key), (JsonNode?)r.Value)));
        return kept;
    }

    private DateTimeOffset Noon(DateOnly day)
    {
        var noon = day.ToDateTime(new TimeOnly(12, 0));
        return new DateTimeOffset(noon, time.LocalTimeZone.GetUtcOffset(noon));
    }

    private static DateOnly? Day(JsonNode? n) => Dates.Parse(Json.Text(n));

    private static string Text(DateOnly d) => d.ToString("yyyy-MM-dd");
}

/// <summary>Meralco's reading on one day, and what the owner's sensors showed at noon.</summary>
internal sealed record MeterPoint(DateTimeOffset Noon, decimal Reading, decimal Total, decimal? Unmeasured);
