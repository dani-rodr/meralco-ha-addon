using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MeralcoBill.Shared;

namespace MeralcoBill.Meralco;

/// <summary>A bill the owner can open. The key stands in for Meralco's id, which stays inside the add-on.</summary>
public sealed record BillEntry(string PdfId, int Year, int Month, bool Replacement, decimal? Kwh, decimal? Amount)
{
    public string Key { get; } = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(PdfId)))[..16];

    /// <summary>Newest first, with that month's usage when Meralco gives it.</summary>
    public static IReadOnlyList<BillEntry> List(IEnumerable<BillFile> files, IReadOnlyList<MonthUse> history) =>
        [.. files.DistinctBy(f => f.PdfId).OrderByDescending(f => (f.Year, f.Month)).ThenByDescending(f => f.Replacement).Select(f =>
        {
            var use = history.FirstOrDefault(h => (h.Year, h.Month) == (f.Year, f.Month));
            return new BillEntry(f.PdfId, f.Year, f.Month, f.Replacement, use?.Kwh, use?.Amount);
        })];

    public JsonObject ToJson() => new()
    {
        ["pdf_id"] = PdfId,
        ["year"] = Year,
        ["month"] = Month,
        ["replacement"] = Replacement,
        ["kwh"] = Kwh,
        ["amount"] = Amount,
    };

    public static BillEntry? From(JsonNode? n) =>
        n is JsonObject o && Json.Text(o["pdf_id"]) is { } id && Json.Number(o["year"]) is { } year && Json.Number(o["month"]) is { } month
            ? new BillEntry(id, (int)year, (int)month, Json.Flag(o["replacement"]), Json.Number(o["kwh"]), Json.Number(o["amount"])) : null;
}

/// <summary>A bill in the archive. Details are what its PDF says. Offered means Meralco still has it: in its current list, or in the older one.</summary>
public sealed record ArchivedBill(BillEntry Bill, bool Listed, bool Older, bool Deleted, JsonObject? Details = null)
{
    public bool Offered => Listed || Older;
}

/// <summary>
/// The owner's bill PDFs. Every bill Meralco offers is downloaded and then kept, also after Meralco drops it, until the owner deletes it.
/// Pages are turned into pictures here, because phones often cannot show a PDF inside a page.
/// </summary>
public sealed partial class BillArchive(MeralcoApi api, string dir, Func<byte[], CancellationToken, Task<BillPdf>> readPdf)
{
    /// <summary>Raise this when the search for older bills changes, so it runs once more.</summary>
    private const int OlderSearch = 1;
    private const int OlderPage = 20, MaxOlderPages = 10, MaxPeriods = 24;
    private readonly string _indexPath = Path.Combine(dir, "index.json");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();
    private JsonObject? _index;
    private string? _serviceId;

    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The bills to show, newest first.</summary>
    public IReadOnlyList<BillEntry> Bills => [.. Items().Where(i => !i.Deleted && (i.Offered || IsSaved(i.Bill))).Select(i => i.Bill)];

    /// <summary>Bills the owner deleted that Meralco can still give back.</summary>
    public IReadOnlyList<BillEntry> Deleted => [.. Items().Where(i => i.Deleted && i.Offered).Select(i => i.Bill)];

    public bool IsSaved(BillEntry bill) => File.Exists(PathOf(bill));

    /// <summary>What the bill's PDF says, or null when it was not read yet.</summary>
    public JsonObject? Details(BillEntry bill) => Items().FirstOrDefault(i => i.Bill.Key == bill.Key)?.Details;

    /// <summary>The billing periods, oldest first: dates, kWh and cost, as read from the PDFs. Enough for a two-year graph.</summary>
    public JsonArray Periods() =>
        [.. Items().Where(i => !i.Deleted).OrderByDescending(i => i.Bill.Replacement).Select(i => i.Details?["values"])
            .Where(v => Dates.Parse(Json.Text(v?["period_start"])) is not null && Dates.Parse(Json.Text(v?["period_end"])) is not null)
            .DistinctBy(v => Json.Text(v!["period_end"])).OrderBy(v => Dates.Parse(Json.Text(v!["period_end"]))).TakeLast(MaxPeriods)
            .Select(v => new JsonObject
            {
                ["start"] = Json.Text(v!["period_start"]),
                ["end"] = Json.Text(v["period_end"]),
                ["kwh"] = Json.Number(v["consumption"]),
                ["cost"] = Json.Number(v["electricity_cost"]),
            })];

    /// <summary>Takes over Meralco's current list. Bills that are no longer in it stay.</summary>
    public void Update(IReadOnlyList<BillEntry> current, string? serviceId)
    {
        _serviceId = serviceId;
        Change(items =>
        {
            var now = current.ToDictionary(b => b.PdfId);
            var kept = items.Select(i => now.Remove(i.Bill.PdfId, out var b)
                ? i with { Bill = b with { Kwh = b.Kwh ?? i.Bill.Kwh, Amount = b.Amount ?? i.Bill.Amount }, Listed = true }
                : i with { Listed = false }).ToList();
            return [.. kept, .. now.Values.Select(b => new ArchivedBill(b, Listed: true, Older: false, Deleted: false))];
        });
    }

    /// <summary>Downloads every bill that is not saved yet, slowly, and looks once for bills older than Meralco's list.</summary>
    public async Task SyncAsync(CancellationToken ct)
    {
        try
        {
            await FindOlderAsync(ct);
            var saved = 0;
            foreach (var bill in Bills.Where(b => !IsSaved(b)))
            {
                try
                {
                    await FileAsync(bill, ct);
                    saved++;
                }
                catch (Exception e) when (e is HttpRequestException { StatusCode: not null } or InvalidDataException)
                {
                    Log.Warn($"could not save the bill for {bill.Year}-{bill.Month:00}: {e.Message}");
                }
                await Task.Delay(Pause, ct);
            }
            foreach (var item in Items().Where(i => Json.Number(i.Details?["reader"]) != BillPdfReader.Version && IsSaved(i.Bill)))
            {
                await ReadAsync(item.Bill, ct); // saved by an earlier version
            }
            if (saved > 0)
            {
                Log.Info($"saved {saved} bill PDF{(saved == 1 ? "" : "s")}, {Bills.Count(IsSaved)} in the archive");
            }
        }
        catch (Exception e) when (e is SignInNeededException or HttpRequestException or InvalidDataException or System.Text.Json.JsonException
            || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            Log.Warn($"saving bills stopped, trying again after the next check: {e.Message}");
        }
    }

    private async Task FindOlderAsync(CancellationToken ct)
    {
        if (_serviceId is null || Json.Number(Index()["older_search"]) == OlderSearch)
        {
            return;
        }
        var found = 0;
        for (var page = 0; page < MaxOlderPages; page++)
        {
            IReadOnlyList<BillFile> files;
            try
            {
                files = BillSummary.AllFiles(await api.PaidBillsAsync(_serviceId, page * OlderPage, OlderPage, ct));
            }
            catch (HttpRequestException e) when ((int?)e.StatusCode is >= 400 and < 500)
            {
                Log.Info($"Meralco has no list of older bills: {e.Message}");
                break;
            }
            var added = 0;
            Change(items =>
            {
                var months = items.Select(i => (i.Bill.Year, i.Bill.Month)).ToHashSet();
                var older = BillEntry.List(files.Where(f => !months.Contains((f.Year, f.Month))), []);
                added = older.Count;
                return [.. items, .. older.Select(b => new ArchivedBill(b, Listed: false, Older: true, Deleted: false))];
            });
            found += added;
            if (added == 0 && page > 0 || files.Count == 0)
            {
                break;
            }
            await Task.Delay(Pause, ct);
        }
        Log.Info($"looked for older bills: {found} found");
        lock (_lock)
        {
            Index()["older_search"] = OlderSearch;
            PrivateFile.WriteJson(_indexPath, Index());
        }
    }

    /// <summary>The path of the PDF, downloading it first if needed.</summary>
    public async Task<string> FileAsync(BillEntry bill, CancellationToken ct)
    {
        var path = PathOf(bill);
        await _gate.WaitAsync(ct);
        try
        {
            if (Items().Any(i => i.Deleted && i.Bill.Key == bill.Key))
            {
                throw new InvalidDataException("this bill was deleted");
            }
            if (!File.Exists(path))
            {
                PrivateFile.WriteBytes(path, await api.BillPdfAsync(bill.PdfId, ct));
                await ReadAsync(bill, ct);
            }
            return path;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ReadAsync(BillEntry bill, CancellationToken ct)
    {
        var details = new JsonObject { ["reader"] = BillPdfReader.Version };
        try
        {
            var pdf = await readPdf(await File.ReadAllBytesAsync(PathOf(bill), ct), ct);
            var problems = pdf.Problems();
            if (problems.Count > 0)
            {
                Log.Warn($"the bill for {bill.Year}-{bill.Month:00} was only partly understood: {string.Join("; ", problems)}");
            }
            (details["values"], details["charges"], details["complete"]) = (pdf.Values(), pdf.ChargesJson(), problems.Count == 0);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or System.ComponentModel.Win32Exception)
        {
            Log.Warn($"the bill for {bill.Year}-{bill.Month:00} could not be read: {e.Message}");
        }
        Change(items => [.. items.Select(i => i.Bill.Key == bill.Key ? i with { Details = details } : i)]);
    }

    /// <summary>Deletes the saved copy and remembers not to download it again.</summary>
    public async Task DeleteAsync(BillEntry bill)
    {
        await _gate.WaitAsync();
        try
        {
            File.Delete(PathOf(bill));
            Change(items => [.. items.Select(i => i.Bill.Key == bill.Key ? i with { Deleted = true } : i).Where(i => !i.Deleted || i.Offered)]);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Restore(BillEntry bill) => Change(items => [.. items.Select(i => i.Bill.Key == bill.Key ? i with { Deleted = false } : i)]);

    private string PathOf(BillEntry bill) => Path.Combine(dir, $"{bill.Key}.pdf");

    private JsonObject Index()
    {
        lock (_lock)
        {
            return _index ??= PrivateFile.ReadJson(_indexPath) ?? [];
        }
    }

    private List<ArchivedBill> Items()
    {
        lock (_lock)
        {
            return [.. (Index()["bills"] as JsonArray ?? []).Where(n => BillEntry.From(n) is not null)
                .Select(n => new ArchivedBill(BillEntry.From(n)!, Json.Flag(n!["listed"]), Json.Flag(n["older"]), Json.Flag(n["deleted"]), n["details"]?.DeepClone() as JsonObject))];
        }
    }

    private void Change(Func<List<ArchivedBill>, IEnumerable<ArchivedBill>> change)
    {
        lock (_lock)
        {
            Index()["bills"] = new JsonArray([.. change(Items())
                .OrderByDescending(i => (i.Bill.Year, i.Bill.Month)).ThenByDescending(i => i.Bill.Replacement).Select(i =>
                {
                    var o = i.Bill.ToJson();
                    (o["listed"], o["older"], o["deleted"]) = (i.Listed, i.Older, i.Deleted);
                    o["details"] = i.Details?.DeepClone();
                    return (JsonNode?)o;
                })]);
            PrivateFile.WriteJson(_indexPath, Index());
        }
    }

    public static async Task<int> PagesAsync(string pdf, CancellationToken ct) =>
        PagesRegex().Match(Encoding.UTF8.GetString(await RunAsync("pdfinfo", [pdf], ct))) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var n)
            ? n : throw new InvalidDataException("the PDF has no pages");

    public static Task<byte[]> PictureAsync(string pdf, int page, CancellationToken ct) =>
        RunAsync("pdftoppm", ["-png", "-singlefile", "-f", $"{page}", "-l", $"{page}", "-scale-to-x", "1500", "-scale-to-y", "-1", pdf], ct);

    private static async Task<byte[]> RunAsync(string program, string[] args, CancellationToken ct)
    {
        using var p = Process.Start(new ProcessStartInfo(program, args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        try
        {
            var error = p.StandardError.ReadToEndAsync(ct);
            using var output = new MemoryStream();
            await p.StandardOutput.BaseStream.CopyToAsync(output, ct);
            await p.WaitForExitAsync(ct);
            await error;
            return p.ExitCode == 0 && output.Length > 0 ? output.ToArray() : throw new InvalidDataException($"{program} failed with exit code {p.ExitCode}");
        }
        catch (OperationCanceledException)
        {
            p.Kill(); // the reader closed the page
            throw;
        }
    }

    [GeneratedRegex(@"^Pages:\s+(\d+)", RegexOptions.Multiline)]
    private static partial Regex PagesRegex();
}
