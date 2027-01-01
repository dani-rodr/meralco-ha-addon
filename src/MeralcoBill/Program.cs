using System.Reflection;
using System.Runtime.InteropServices;
using MeralcoBill.Config;
using MeralcoBill.HomeAssistant;
using MeralcoBill.Login;
using MeralcoBill.Meralco;
using MeralcoBill.Mqtt;
using MeralcoBill.Polling;
using MeralcoBill.Shared;
using MeralcoBill.Web;

const string Usage = """
    MeralcoBill: My Meralco -> Home Assistant over MQTT

      run                   the add-on's service: page on port 8099, checks on a schedule
      parse <bill.pdf>      read a bill PDF and print the values
      check-login-browser   check that the sign-in window's programs start

    Outside the add-on, options come from MERALCO_<OPTION> env vars, the broker from MQTT_HOST/MQTT_PORT/
    MQTT_USERNAME/MQTT_PASSWORD, and files go to MERALCO_DATA_DIR (default ./data).
    """;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; cts.Cancel(); });
var ct = cts.Token;

switch (args.FirstOrDefault() ?? "run")
{
    case "run":
        break;
    case "parse" when args.Length == 2:
        var bill = await BillPdfReader.ReadAsync(await File.ReadAllBytesAsync(args[1], ct), ct);
        Console.WriteLine($"""
            period        {bill.PeriodStart:yyyy-MM-dd} to {bill.PeriodEnd:yyyy-MM-dd}, billed {bill.BillDate:yyyy-MM-dd}
            to pay        {bill.AmountToPay:N2} by {bill.DueDate:yyyy-MM-dd}
            real cost     {bill.ElectricityCost:N2} before {bill.AppliedCredits:N2} in credits
            consumption   {bill.ConsumptionKwh} kWh ({bill.PreviousReading} to {bill.CurrentReading}) at {bill.RatePerKwh}/kWh
            next reading  {bill.NextReadingDate:yyyy-MM-dd}
            """);
        foreach (var (name, amount) in bill.Charges)
        {
            Console.WriteLine($"  {name}: {amount:N2}");
        }
        Console.WriteLine(bill.Problems() is { Count: > 0 } p ? $"PROBLEMS: {string.Join("; ", p)}" : "everything adds up");
        return 0;
    case "check-login-browser":
        return await LoginBrowser.CheckAsync(ct) ? 0 : 1;
    default:
        Console.WriteLine(Usage);
        return args[0] is "help" or "--help" or "-h" ? 0 : 2;
}

var options = AddonOptions.Load();
var runtime = Runtime.Detect();
Log.MinLevel = Log.Parse(options.LogLevel);
Directory.CreateDirectory(runtime.DataDir);
var version = Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);
Log.Info($"Meralco Bill {version} starting (schedule {options.CheckSchedule}, time zone {TimeZoneInfo.Local.Id})");

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
var ha = new HaClient(http, runtime, options);
var api = new MeralcoApi(http, runtime.ApiBase, new SessionStore(Path.Combine(runtime.DataDir, "session.json")), TimeProvider.System);

_ = Task.Run(async () =>
{
    // Temporary: finds where the app gets its Payment History from. Reads public code only, never the account.
    try
    {
        var code = await http.GetStringAsync(new Uri(runtime.AppUrl, "main.dart.js"), ct);
        foreach (var pattern in new[] { @".{0,300}offset=.{0,300}", @".{0,200}[""']/?(?:sin|can|paid|unpaid)/?[""'].{0,200}", @".{0,250}(?:receipt_|_receipt|transaction_|payment_date|date_paid|official_receipt|or_number|pdf_id).{0,250}" })
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(code, pattern).Take(25))
            {
                Log.Debug($"app code: {m.Value}");
            }
        }
    }
    catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
    {
        Log.Debug($"app code not read: {e.Message}");
    }
}, ct);

var archive = new BillArchive(api, Path.Combine(runtime.DataDir, "bills"), BillPdfReader.ReadAsync);
BillPoller? poller = null;
using var mqtt = new MqttPublisher(ha.MqttBrokerAsync, options.MqttTopicPrefix, version, () => poller?.RefreshNow());
poller = new BillPoller(api, options, ha, mqtt.SetAsync, BillPdfReader.ReadAsync, Path.Combine(runtime.DataDir, "state.json"), TimeProvider.System,
    new MeterTracker(ha, options, Path.Combine(runtime.DataDir, "meter.json"), TimeProvider.System), archive);

var login = new LoginBrowser(runtime, options.RememberBrowser, async (session, c) =>
{
    await api.AdoptAsync(session, c);
    if (session.CanRenew)
    {
        await api.RenewAsync(c); // prove right away that renewing works without the browser
    }
    poller.RefreshNow();
});

if (!options.RememberBrowser)
{
    await login.ForgetAsync(); // the option was turned off
}

await using var web = WebUi.Build(runtime, api, login, poller, archive);
await web.StartAsync(ct);
try
{
    await Task.WhenAll(mqtt.RunAsync(ct), poller.RunAsync(ct));
}
catch (OperationCanceledException)
{
}
await login.StopAsync();
await web.StopAsync(CancellationToken.None);
return 0;
