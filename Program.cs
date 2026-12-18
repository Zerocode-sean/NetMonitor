using NetMonitor;
using Microsoft.Extensions.Options;
using NetMonitor.Analysis;
using NetMonitor.Data;
using NetMonitor.Scanner;

// "dotnet run -- --evaluate" measures the latency detector on synthetic traces and exits (no web server).
if (args.Contains("--evaluate"))
{
    Evaluation.Run();
    return;
}

// "dotnet run -- --check-identity" runs scripted scans against a temporary database and checks that devices are
// recognised correctly (missing MAC, changed MAC, address reuse) without a network. Exits without starting the server.
if (args.Contains("--check-identity"))
{
    IdentityCheck.Run();
    return;
}

var builder = WebApplication.CreateBuilder(args);

// Resolve the persistent database location and migrate existing data if necessary.
string databasePath = DatabasePathResolver.Resolve(
    builder.Configuration["Scanner:DbPath"] ?? "netmonitor.db");

// Override the configured relative path with the resolved absolute path.
builder.Configuration["Scanner:DbPath"] = databasePath;

Console.WriteLine($"NetMonitor database: {databasePath}");


builder.Services.Configure<ScannerOptions>(builder.Configuration.GetSection("Scanner"));
builder.Services.Configure<AnalysisOptions>(builder.Configuration.GetSection("Analysis"));
builder.Services.Configure<RiskOptions>(builder.Configuration.GetSection("Risk"));
builder.Services.Configure<PresenceOptions>(builder.Configuration.GetSection("Presence"));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<LatencyAnalyzer>();
builder.Services.AddSingleton<RiskScorer>();
builder.Services.AddSingleton<PresenceMonitor>();
builder.Services.AddHostedService<ScannerWorker>();

var app = builder.Build();

app.UseDefaultFiles();   // serves wwwroot/index.html at /
app.UseStaticFiles();

app.MapGet("/api/summary", (Store store) => store.GetSummary());
app.MapGet("/api/devices", (Store store) => store.GetDevices());
app.MapGet("/api/devices/{id:long}/history",
    (long id, int? hours, Store store) => store.GetHistory(id, Math.Clamp(hours ?? 24, 1, 336)));
app.MapGet("/api/events",
    (int? limit, long? deviceId, Store store) => store.GetEvents(Math.Clamp(limit ?? 50, 1, 500), deviceId));
app.MapGet("/api/devices/{id:long}/analysis", (long id, LatencyAnalyzer analyzer) => analyzer.DiagnoseDevice(id));
// Pipeline test: writes a burst of high-latency readings (baseline + (ZThreshold + 2) standard deviations) and runs the
// detector straight away. If no alert appears, the response says why. Off unless Analysis:AllowFaultInjection is true.
app.MapPost("/api/devices/{id:long}/inject-latency",
    (long id, Store store, LatencyAnalyzer analyzer, IOptions<AnalysisOptions> options) =>
    {
        var o = options.Value;
        if (!o.AllowFaultInjection)
            return Results.Json(new { error = "Fault injection is off. Set Analysis:AllowFaultInjection to true in appsettings.json." },
                statusCode: 403);

        var before = analyzer.DiagnoseDevice(id);
        if (before.BaselineMeanMs is null || before.BaselineStdMs is null)
            return Results.BadRequest(new { error = before.Reason });

        double latency = before.BaselineMeanMs.Value + (o.ZThreshold + 2) * before.BaselineStdMs.Value;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var readings = Enumerable.Repeat(latency, o.ConsecutiveSamples).ToList();

        if (!store.InsertSyntheticReadings(id, now, readings))
            return Results.NotFound(new { error = "No such device, or no scans recorded yet." });

        int raised = analyzer.Analyze(now);
        return Results.Ok(new
        {
            injectedLatencyMs = Math.Round(latency, 1),
            readingsAdded = readings.Count,
            alertsRaised = raised,
            diagnosis = analyzer.DiagnoseDevice(id)
        });
    });
app.MapGet("/api/devices/{id:long}/presence", (long id, PresenceMonitor presence) => presence.View(id));
app.MapGet("/api/risk", (RiskScorer scorer) => scorer.AssessAll());
app.MapGet("/api/devices/{id:long}/risk",
    (long id, RiskScorer scorer) => scorer.Assess(id, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
app.MapGet("/api/predictions",
    (int? limit, long? deviceId, Store store) => store.GetPredictions(Math.Clamp(limit ?? 50, 1, 500), deviceId));

app.Run();
