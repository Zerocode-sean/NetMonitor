using NetMonitor;
using Microsoft.Extensions.Options;
using NetMonitor.Analysis;
using NetMonitor.Data;
using NetMonitor.Research;
using NetMonitor.Scanner;

// "dotnet run -- --evaluate" measures the latency detector on synthetic traces and exits (no web server).
if (args.Contains("--evaluate"))
{
    Evaluation.Run();
    return;
}

// "dotnet run -- --check-export" checks that the research export contains no addresses, MACs or names, and that consent is respected.
if (args.Contains("--check-export"))
{
    ExportCheck.Run();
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

// Only answer requests addressed to this computer. This stops a web page in the user's browser from reaching the API under
// another host name (DNS rebinding). appsettings.json can override it.
if (string.IsNullOrEmpty(builder.Configuration["AllowedHosts"]))
    builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1;[::1]";

builder.Services.Configure<ScannerOptions>(builder.Configuration.GetSection("Scanner"));
builder.Services.Configure<AnalysisOptions>(builder.Configuration.GetSection("Analysis"));
builder.Services.Configure<RiskOptions>(builder.Configuration.GetSection("Risk"));
builder.Services.Configure<PresenceOptions>(builder.Configuration.GetSection("Presence"));
builder.Services.Configure<ResearchOptions>(builder.Configuration.GetSection("Research"));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<NetworkState>();
builder.Services.AddSingleton<LatencyAnalyzer>();
builder.Services.AddSingleton<RiskScorer>();
builder.Services.AddSingleton<PresenceMonitor>();
builder.Services.AddSingleton<InstallIdentity>();
builder.Services.AddSingleton<ResearchExport>();
builder.Services.AddSingleton<ResearchService>();
builder.Services.AddHostedService<ScannerWorker>();

var app = builder.Build();

app.UseDefaultFiles();   // serves wwwroot/index.html at /
app.UseStaticFiles();

app.MapGet("/api/summary", (Store store) => store.GetSummary());
app.MapGet("/api/devices", (Store store, NetworkState network) =>
    store.GetDevices().Select(d => d with { OnCurrentNetwork = network.Id is null || d.NetworkId == network.Id }));
app.MapGet("/api/network", (NetworkState network) => new { id = network.Id, subnet = network.Subnet });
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
// Sharing data for research: status and consent text, a preview, consent changes, and the download. Changes and the download
// need the X-NetMonitor header, which only this application's own page sends.
app.MapGet("/api/research", (ResearchService research) => research.Status());
app.MapGet("/api/research/preview", (int? days, ResearchService research) => research.Preview(Math.Clamp(days ?? 14, 1, 90)));
app.MapPost("/api/research/consent", (HttpRequest request, ConsentRequest body, ResearchService research) =>
{
    if (!RequestGuard.IsFromApp(request)) return Results.BadRequest(new { error = "Missing X-NetMonitor header." });
    research.SetConsent(body.Granted);
    return Results.Ok(research.Status());
});
app.MapPost("/api/research/export", (HttpRequest request, int? days, ResearchService research) =>
{
    if (!RequestGuard.IsFromApp(request)) return Results.BadRequest(new { error = "Missing X-NetMonitor header." });
    var file = research.Export(Math.Clamp(days ?? 14, 1, 90));
    return file is null
        ? Results.Json(new { error = "Consent has not been given, or sharing is not set up in this build." }, statusCode: 403)
        : Results.File(file, "application/gzip", research.FileName());
});
app.MapPost("/api/research/reset-id", (HttpRequest request, InstallIdentity identity, ResearchService research) =>
{
    if (!RequestGuard.IsFromApp(request)) return Results.BadRequest(new { error = "Missing X-NetMonitor header." });
    identity.Reset();
    return Results.Ok(research.Status());
});
app.MapGet("/api/risk", (RiskScorer scorer, NetworkState network) => scorer.AssessAll(network.Id));
app.MapGet("/api/devices/{id:long}/risk",
    (long id, RiskScorer scorer) => scorer.Assess(id, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
app.MapGet("/api/predictions",
    (int? limit, long? deviceId, Store store) => store.GetPredictions(Math.Clamp(limit ?? 50, 1, 500), deviceId));

app.Run();
