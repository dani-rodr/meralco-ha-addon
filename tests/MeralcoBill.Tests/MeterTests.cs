using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using MeralcoBill.Config;
using MeralcoBill.HomeAssistant;
using Microsoft.Extensions.Time.Testing;

namespace MeralcoBill.Tests;

/// <summary>A home whose sensors count 20 kWh a day, 0.84 of it (35 W) assumed, while the meter really counts more.</summary>
public class MeterTests
{
    private const string Last = "input_number.last_month_reading", Offset = "input_number.energy_offset", Watts = "input_number.wattage_unaccounted";
    private static readonly TimeSpan Manila = TimeSpan.FromHours(8);
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly Dictionary<string, decimal> _numbers = new() { [Last] = 8600m, [Offset] = 100m, [Watts] = 35m };
    private readonly List<string> _messages = [];
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 4, 14, 9, 0, 0, Manila));
    private readonly string _state = Helpers.TempFile("meter.json");
    private MeterTracker _tracker;
    private bool _statistics = true;
    private string? _refuse;

    public MeterTests()
    {
        _time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("PH", Manila, "PH", "PH"));
        _tracker = Tracker();
    }

    private MeterTracker Tracker()
    {
        var options = new AddonOptions { NotifyService = "phone" };
        return new MeterTracker(new HaClient(new HttpClient(new FakeHttp(Answer)), new Runtime(".", "http://ha.test", "token", false, Helpers.Api, Helpers.Api), options), options, _state, _time);
    }

    /// <summary>The energy total at a moment: 8,500 at noon on March 12, then 20 kWh a day.</summary>
    private static decimal Total(DateTimeOffset at) => 8500m + (20m * (decimal)(at - new DateTimeOffset(2026, 3, 12, 12, 0, 0, Manila)).TotalDays);

    private (HttpStatusCode, string) Answer(HttpRequestMessage r)
    {
        var path = r.RequestUri!.AbsolutePath;
        if (path.StartsWith("/api/states/", StringComparison.Ordinal))
        {
            return _numbers.TryGetValue(path["/api/states/".Length..], out var n)
                ? (HttpStatusCode.OK, new JsonObject { ["state"] = n.ToString(CultureInfo.InvariantCulture) }.ToJsonString())
                : (HttpStatusCode.NotFound, "{}");
        }
        using var reader = new StreamReader(r.Content!.ReadAsStream());
        var body = JsonNode.Parse(reader.ReadToEnd())!;
        switch (path)
        {
            case "/api/services/notify/phone":
                _messages.Add((string)body["message"]!);
                return (HttpStatusCode.OK, "[]");
            case "/api/services/input_number/set_value" when (string)body["entity_id"]! == _refuse:
                return (HttpStatusCode.InternalServerError, "");
            case "/api/services/input_number/set_value":
                _numbers[(string)body["entity_id"]!] = (decimal)body["value"]!;
                return (HttpStatusCode.OK, "[]");
            case "/api/services/recorder/get_statistics":
                Assert.Equal("?return_response", r.RequestUri.Query);
                var at = DateTimeOffset.Parse((string)body["end_time"]!, CultureInfo.InvariantCulture);
                JsonArray Row(decimal v) => [new JsonObject { ["state"] = v }];
                return (HttpStatusCode.OK, new JsonObject
                {
                    ["service_response"] = new JsonObject
                    {
                        ["statistics"] = _statistics
                            ? new JsonObject { ["sensor.energy_total"] = Row(Total(at)), ["sensor.energy_miscellaneous"] = Row((Total(at) - 8500m) * 0.042m) }
                            : new JsonObject(),
                    },
                }.ToJsonString());
            default:
                throw new InvalidOperationException(path);
        }
    }

    /// <summary>The bill read on the 12th of a month. The meter counted `kwh`.</summary>
    private static JsonObject Bill(int month, decimal previous, decimal kwh) => new()
    {
        ["period_start"] = $"2026-{month - 1:00}-13",
        ["period_end"] = $"2026-{month:00}-12",
        ["next_reading_date"] = $"2026-{month + 1:00}-12",
        ["previous_reading"] = previous,
        ["meter_reading"] = previous + kwh,
    };

    private void At(int month, int day, int hour, int minute = 0) => _time.SetUtcNow(new DateTimeOffset(2026, month, day, hour, minute, 0, Manila));

    [Fact]
    public async Task First_bill_sets_the_last_reading_but_trusts_the_offset_and_watts()
    {
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        Assert.Equal((9225m, 100m, 35m), (_numbers[Last], _numbers[Offset], _numbers[Watts]));
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        Assert.Single(_messages);
    }

    [Fact]
    public async Task A_whole_month_ends_with_everything_matching_the_meter()
    {
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        _messages.Clear();

        At(5, 12, 12, 5);
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        Assert.Equal(9225m, _numbers[Last]); // statistics for noon are not written yet

        At(5, 12, 20); // the add-on was off at noon
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        Assert.Equal(8500m + (20m * 61) + 100m, _numbers[Last]);

        At(5, 15, 9);
        _tracker = Tracker(); // a restart in between changes nothing
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        await _tracker.TickAsync(Bill(5, 9225m, 605m), Ct);

        // 1,230 kWh billed over 61 days against 1,220 counted: 10 kWh more, or 7 W on top of 35.
        Assert.Equal((9830m, 110m, 42m), (_numbers[Last], _numbers[Offset], _numbers[Watts]));
        Assert.Equal("Meralco read 9,830. Your estimate was 10 kWh too low. Offset: 100 to 110. Unmeasured power: 35 to 42 W, from your last 2 bills.", Assert.Single(_messages));
    }

    [Fact]
    public async Task Leaves_an_offset_that_was_set_by_hand_after_the_reading_day()
    {
        At(5, 12, 13);
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        _numbers[Offset] = 111m;
        await _tracker.TickAsync(Bill(5, 9225m, 605m), Ct);
        Assert.Equal((9830m, 111m), (_numbers[Last], _numbers[Offset]));
    }

    [Fact]
    public async Task An_old_bill_never_undoes_the_reading_day()
    {
        At(5, 13, 9);
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        Assert.Equal(9820m, _numbers[Last]);
        Assert.Empty(_messages);
    }

    [Fact]
    public async Task Waits_for_statistics_and_retries_a_refused_change()
    {
        At(5, 12, 13);
        _statistics = false;
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        Assert.Equal(8600m, _numbers[Last]);
        _statistics = true;
        _refuse = Last;
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        _refuse = null;
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        Assert.Equal(9820m, _numbers[Last]);
    }

    [Fact]
    public async Task Leaves_big_steps_alone_and_says_so()
    {
        await _tracker.TickAsync(Bill(4, 8600m, 620m), Ct);
        At(5, 12, 13);
        await _tracker.TickAsync(Bill(4, 8600m, 620m), Ct);
        _messages.Clear();
        await _tracker.TickAsync(Bill(5, 9220m, 900m), Ct);
        Assert.Equal((10120m, 100m, 35m), (_numbers[Last], _numbers[Offset], _numbers[Watts]));
        Assert.Contains("Check your energy sensors", Assert.Single(_messages));
    }

    [Fact]
    public async Task Is_quiet_without_the_helpers()
    {
        _numbers.Clear();
        await _tracker.TickAsync(Bill(4, 8600m, 625m), Ct);
        Assert.Empty(_messages);
        Assert.Empty(_numbers);
    }

    [Fact]
    public void Follows_the_month_while_the_bill_is_late()
    {
        var next = new DateOnly(2026, 5, 12);
        DateTimeOffset On(int month, int day, int hour) => new(2026, month, day, hour, 0, 0, Manila);
        Assert.Null(_tracker.LatestReadingDay(next, On(5, 12, 11)));
        Assert.Equal(next, _tracker.LatestReadingDay(next, On(5, 12, 12)));
        Assert.Equal(new DateOnly(2026, 6, 12), _tracker.LatestReadingDay(next, On(6, 20, 9)));
    }

    [Fact]
    public void Watts_ignore_a_reset_sensor_and_never_go_below_zero()
    {
        MeterPoint P(int month, decimal reading, decimal total, decimal unmeasured) => new(new DateTimeOffset(2026, month, 12, 12, 0, 0, Manila), reading, total, unmeasured);
        Assert.Null(MeterTracker.UnmeasuredWatts([P(3, 100, 100, 10), P(4, 700, 700, 35)]));
        Assert.Null(MeterTracker.UnmeasuredWatts([P(3, 100, 9000, 10), P(4, 700, 100, 35), P(5, 1300, 700, 60)]));
        Assert.Equal((0m, 2), MeterTracker.UnmeasuredWatts([P(3, 100, 100, 10), P(4, 600, 700, 35), P(5, 1100, 1300, 60)]));
        // Only the last three bills count.
        Assert.Equal(3, MeterTracker.UnmeasuredWatts([P(1, 0, 0, 0), P(2, 600, 600, 25), P(3, 1200, 1200, 50), P(4, 1800, 1800, 75), P(5, 2400, 2400, 100)])!.Value.Bills);
    }
}
