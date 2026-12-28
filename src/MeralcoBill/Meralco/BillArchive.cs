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

/// <summary>
/// The bill PDFs behind the page's list. Each is downloaded when first opened and then kept, so it also opens while signed out.
/// Pages are turned into pictures here, because phones often cannot show a PDF inside a page.
/// </summary>
public sealed partial class BillArchive(MeralcoApi api, string dir)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The path of the PDF, downloading it first if needed.</summary>
    public async Task<string> FileAsync(BillEntry bill, CancellationToken ct)
    {
        var path = Path.Combine(dir, $"{bill.Key}.pdf");
        await _gate.WaitAsync(ct);
        try
        {
            if (!File.Exists(path))
            {
                PrivateFile.WriteBytes(path, await api.BillPdfAsync(bill.PdfId, ct));
            }
            return path;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        finally
        {
            _gate.Release();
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
