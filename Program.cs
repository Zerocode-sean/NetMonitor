using NetMonitor;
using NetMonitor.Analysis;
using NetMonitor.Data;
using NetMonitor.Scanner;

// "dotnet run -- --evaluate" measures the latency detector on synthetic traces and exits (no web server).
if (args.Contains("--evaluate"))
{
    Evaluation.Run();
    return;
}

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<ScannerOptions>(builder.Configuration.GetSection("Scanner"));
builder.Services.Configure<AnalysisOptions>(builder.Configuration.GetSection("Analysis"));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<LatencyAnalyzer>();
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
app.MapGet("/api/predictions",
    (int? limit, long? deviceId, Store store) => store.GetPredictions(Math.Clamp(limit ?? 50, 1, 500), deviceId));

app.Run();
