using NetMonitor;
using NetMonitor.Data;
using NetMonitor.Scanner;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<ScannerOptions>(builder.Configuration.GetSection("Scanner"));
builder.Services.AddSingleton<Store>();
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

app.Run();
