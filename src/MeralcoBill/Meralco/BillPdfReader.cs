using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace MeralcoBill.Meralco;

/// <summary>
/// Reads a Meralco bill with poppler's `pdftotext -bbox`, which gives each word's position. Values are then found
/// next to or below their printed label, so the two-column layout does not matter.
/// </summary>
public static partial class BillPdfReader
{
    /// <summary>Raise this when the reader changes, so the current bill is read again after an update.</summary>
    public const int Version = 5;

    internal sealed record Word(string Text, double X0, double Y0, double X1, double Y1)
    {
        public double Height => Y1 - Y0;
        public double MidY => (Y0 + Y1) / 2;
    }

    private static readonly (string Key, string Label)[] ChargeLabels =
    [
        ("generation", "Generation"), ("transmission", "Transmission"), ("system_loss", "System Loss"),
        ("distribution", "Distribution (Meralco)"), ("senior_citizen", "Senior Citizen"),
        ("government_taxes", "Government Taxes"), ("universal_charges", "Universal Charges"),
        ("fit_all", "FIT-All (Renewable)"), ("gea_all", "GEA-All (Renewable)"), ("lifeline", "Lifeline"),
        ("subsidies", "Subsidies"), ("other_charges", "Other Charges"), ("applied_credits", "Applied Credits"),
    ];

    public static async Task<BillPdf> ReadAsync(byte[] pdf, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"meralco-{Guid.NewGuid():N}.pdf");
        try
        {
            await File.WriteAllBytesAsync(path, pdf, ct);
            using var p = Process.Start(new ProcessStartInfo("pdftotext", ["-bbox", "-l", "2", path, "-"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            var error = p.StandardError.ReadToEndAsync(ct);
            var html = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            await error;
            return p.ExitCode == 0 ? Parse(html) : throw new InvalidDataException($"pdftotext failed with exit code {p.ExitCode}");
        }
        finally
        {
            File.Delete(path);
        }
    }

    internal static BillPdf Parse(string bboxHtml)
    {
        var words = Words(bboxHtml);
        var lines = Lines(words);

        decimal? Number(string label) => Below(lines, label).Select(FirstNumber).FirstOrDefault(n => n is not null);

        var period = Below(lines, "Billing Period").Select(t => PeriodRegex().Match(t)).FirstOrDefault(m => m.Success);
        var periodEnd = Dates.Parse(period?.Groups[2].Value);
        // The billing period is printed so close to the bill date that both can read as one text, so take the period out.
        // No other date is before the period's end, but a bill can be issued on that same day.
        DateOnly? Date(string label) => Below(lines, label).SelectMany(t => DateRegex().Matches(PeriodRegex().Replace(t, " "))).Select(m => Dates.Parse(m.Value))
            .FirstOrDefault(d => d is not null && (periodEnd is null || d >= periodEnd));

        var charges = new Dictionary<string, decimal>();
        foreach (var (key, label) in ChargeLabels)
        {
            // The summary comes first; later pages repeat some labels in the detailed computation.
            if (Beside(lines, label).Select(Amount).FirstOrDefault(a => a is not null) is { } amount)
            {
                charges[key] = key == "applied_credits" ? -Math.Abs(amount) : amount;
            }
        }
        var periodCharges = Beside(lines, "Charges for this billing period").Select(Amount).FirstOrDefault(a => a is not null);
        var others = OtherCharges(lines);
        if (charges.TryGetValue("subsidies", out var subsidies) && subsidies == charges.GetValueOrDefault("senior_citizen") + charges.GetValueOrDefault("lifeline"))
        {
            charges.Remove("subsidies"); // some months print it as the subtotal of those two
        }
        if (periodCharges is { } printed && charges.Values.Sum() - printed is var excess && excess > 0.05m
            && charges.Where(c => Math.Abs(c.Value - excess) <= 0.05m).ToList() is { Count: 2 } twins)
        {
            charges.Remove(twins[1].Key); // one amount printed for two names
        }
        if (periodCharges is { } total && charges.Count > 0 && total - charges.Values.Sum() is var gap && Math.Abs(gap) > 0.05m)
        {
            // Some months have lines that are not in the list above. Only trust them when they make the bill add up.
            var missing = others.Where(o => Math.Abs(o.Amount - gap) <= 0.05m).Take(1).ToList();
            if (missing.Count == 0 && Math.Abs(others.Sum(o => o.Amount) - gap) <= 0.05m)
            {
                missing = others;
            }
            foreach (var (key, amount) in missing)
            {
                charges[key] = charges.GetValueOrDefault(key) + amount;
            }
        }
        return new BillPdf
        {
            OtherLines = [.. others.Select(o => o.Key).Where(k => !charges.ContainsKey(k))],
            PeriodStart = Dates.Parse(period?.Groups[1].Value),
            PeriodEnd = periodEnd,
            BillDate = Date("Bill Date"),
            DueDate = Date("Due Date"),
            NextReadingDate = Date("Date of Next Meter Reading"),
            CurrentReading = Number("Current Reading"),
            PreviousReading = Number("Previous Reading"),
            ConsumptionKwh = Number("Actual Consumption"),
            RatePerKwh = Number("Your rate this month"),
            AmountToPay = Beside(lines, "Total Amount Due").Select(Amount).FirstOrDefault(a => a is not null),
            PeriodCharges = periodCharges,
            Charges = charges,
        };
    }

    /// <summary>Lines with an amount in the charges list whose name this reader does not know.</summary>
    private static List<(string Key, decimal Amount)> OtherCharges(List<List<Word>> lines)
    {
        var found = new List<(string, decimal)>();
        foreach (var (at, start, _) in Find(lines, "Charges for this billing period").Take(1))
        {
            var left = lines[at][start].X0 - 2;
            foreach (var line in lines.Skip(at + 1).Select(l => l.Where(w => w.X0 >= left).ToList()).TakeWhile(l => !Join(l).StartsWith("Total", StringComparison.OrdinalIgnoreCase)))
            {
                var text = Join(line);
                var name = NameRegex().Match(text).Value.Trim();
                if (name.Length > 0 && Amount(text) is { } amount && !ChargeLabels.Any(c => text.StartsWith(c.Label, StringComparison.OrdinalIgnoreCase)))
                {
                    found.Add((SymbolsRegex().Replace(name.ToLowerInvariant(), "_").Trim('_'), amount));
                }
            }
        }
        return found;
    }

    private static List<Word> Words(string html)
    {
        var words = new List<Word>();
        double offset = 0, pageHeight = 0;
        foreach (Match m in TagRegex().Matches(html))
        {
            if (m.Groups["page"].Success)
            {
                offset += pageHeight;
                pageHeight = Num(m.Groups["page"].Value) + 100;
                continue;
            }
            var text = WebUtility.HtmlDecode(m.Groups["t"].Value).Trim();
            if (text.Length > 0)
            {
                words.Add(new Word(text, Num(m.Groups["x0"].Value), Num(m.Groups["y0"].Value) + offset, Num(m.Groups["x1"].Value), Num(m.Groups["y1"].Value) + offset));
            }
        }
        return words;

        static double Num(string s) => double.Parse(s, CultureInfo.InvariantCulture);
    }

    private static List<List<Word>> Lines(List<Word> words)
    {
        var lines = new List<List<Word>>();
        foreach (var w in words.OrderBy(w => w.MidY))
        {
            if (lines.LastOrDefault() is { } line && Math.Abs(line[0].MidY - w.MidY) < Math.Min(line[0].Height, w.Height) * 0.4)
            {
                line.Add(w);
            }
            else
            {
                lines.Add([w]);
            }
        }
        lines.ForEach(l => l.Sort((a, b) => a.X0.CompareTo(b.X0)));
        return lines;
    }

    /// <summary>Text runs just below each occurrence of the label that overlap it horizontally, nearest first.</summary>
    private static IEnumerable<string> Below(List<List<Word>> lines, string label)
    {
        foreach (var (i, start, count) in Find(lines, label))
        {
            var (x0, x1, y1, h) = (lines[i][start].X0, lines[i][start + count - 1].X1, lines[i][start].Y1, lines[i][start].Height);
            foreach (var line in lines.Skip(i + 1).TakeWhile(l => l[0].Y0 < y1 + (h * 3)))
            {
                foreach (var run in Runs(line).Where(r => r[0].X0 < x1 && r[^1].X1 > x0))
                {
                    yield return Join(run);
                }
            }
        }
    }

    /// <summary>What follows each occurrence of the label on the same line.</summary>
    private static IEnumerable<string> Beside(List<List<Word>> lines, string label) =>
        Find(lines, label).Select(f => Join(lines[f.Line].Skip(f.Start + f.Count)));

    private static IEnumerable<(int Line, int Start, int Count)> Find(List<List<Word>> lines, string label)
    {
        var wanted = label.Split(' ');
        for (var i = 0; i < lines.Count; i++)
        {
            for (var s = 0; s + wanted.Length <= lines[i].Count; s++)
            {
                if (wanted.Select((w, k) => string.Equals(w, lines[i][s + k].Text.TrimEnd(':'), StringComparison.OrdinalIgnoreCase)).All(x => x))
                {
                    yield return (i, s, wanted.Length);
                }
            }
        }
    }

    private static IEnumerable<List<Word>> Runs(List<Word> line)
    {
        var run = new List<Word>();
        foreach (var w in line)
        {
            if (run.Count > 0 && w.X0 - run[^1].X1 > Math.Max(w.Height, run[^1].Height) * 0.8)
            {
                yield return run;
                run = [];
            }
            run.Add(w);
        }
        yield return run;
    }

    private static string Join(IEnumerable<Word> words) => string.Join(' ', words.Select(w => w.Text));

    /// <summary>A peso amount with centavos; the last one on the line.</summary>
    internal static decimal? Amount(string text) => AmountRegex().Matches(text) is { Count: > 0 } m ? ToDecimal(m[^1]) : null;

    private static decimal? FirstNumber(string text) => NumberRegex().Match(text) is { Success: true } m ? ToDecimal(m) : null;

    private static decimal ToDecimal(Match m) =>
        decimal.Parse(m.Value.Replace(",", "").Replace(" ", ""), NumberStyles.Number, CultureInfo.InvariantCulture);

    [GeneratedRegex("""<page[^>]*height="(?<page>[\d.]+)"|<word xMin="(?<x0>[\d.-]+)" yMin="(?<y0>[\d.-]+)" xMax="(?<x1>[\d.-]+)" yMax="(?<y1>[\d.-]+)">(?<t>[^<]*)</word>""")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z ()/&.,'-]*")]
    private static partial Regex NameRegex();

    [GeneratedRegex("[^a-z]+")]
    private static partial Regex SymbolsRegex();

    [GeneratedRegex(@"\d{1,2} [A-Za-z]{3} \d{4}")]
    private static partial Regex DateRegex();

    [GeneratedRegex(@"(\d{1,2} [A-Za-z]{3} \d{4}) (?:to|-) (\d{1,2} [A-Za-z]{3} \d{4})")]
    private static partial Regex PeriodRegex();

    [GeneratedRegex(@"-? ?\d[\d,]*\.\d{2}(?!\d)")]
    private static partial Regex AmountRegex();

    [GeneratedRegex(@"\d[\d,]*(?:\.\d+)?")]
    private static partial Regex NumberRegex();
}
