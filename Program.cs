using NetMonitor;
using NetMonitor.Data;
using NetMonitor.Scanner;


var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<ScannerOptions>(builder.Configuration.GetSection("Scanner"));
builder.Services.AddSingleton<Store>();
builder.Services.AddHostedService<ScannerWorker>();

var app = builder.Build();
// Smoke-test endpoint; the dashboard API grows from here.
app.MapGet("/api/devices", (Store store) => store.GetDevices());

app.Run();

