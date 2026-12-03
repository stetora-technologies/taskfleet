using System.Security.Cryptography;
using System.Text;
using TaskFleet.Server;
using TaskFleet.Shared;

// Anchor everything to the exe's folder: a Windows service starts in C:\Windows\System32.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.Services.AddWindowsService(o => o.ServiceName = "TaskFleet Server");

var settings = builder.Configuration.GetSection("TaskFleet").Get<ServerSettings>() ?? new ServerSettings();
if (settings.ApiKey.Trim().Length < 16)
    throw new InvalidOperationException(
        "Set TaskFleet:ApiKey in appsettings.json to a random string of at least 16 characters. " +
        "Agents and the dashboard use it to authenticate.");

var dbPath = Path.IsPathRooted(settings.DatabasePath)
    ? settings.DatabasePath
    : Path.Combine(AppContext.BaseDirectory, settings.DatabasePath);

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(new Db(dbPath));
builder.Services.AddHostedService<Pruner>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

// Every API call, from agents and from the dashboard, must carry the key.
var expectedKey = Encoding.UTF8.GetBytes(settings.ApiKey.Trim());
var api = app.MapGroup("/api").AddEndpointFilter(async (context, next) =>
{
    var supplied = Encoding.UTF8.GetBytes(context.HttpContext.Request.Headers[Wire.ApiKeyHeader].ToString());
    return CryptographicOperations.FixedTimeEquals(supplied, expectedKey)
        ? await next(context)
        : Results.Unauthorized();
});

api.MapPost("/ingest/inventory", (InventoryReport report, Db db) =>
{
    if (string.IsNullOrWhiteSpace(report.Server)) return Results.BadRequest("Server name is required.");
    if (report.Tasks is null) return Results.BadRequest("Tasks is required. Send an empty list for a server with no tasks.");
    db.SaveInventory(report);
    return Results.Ok();
});

api.MapPost("/ingest/events", (EventBatch batch, Db db) =>
{
    if (string.IsNullOrWhiteSpace(batch.Server)) return Results.BadRequest("Server name is required.");
    if (batch.Events is null) return Results.BadRequest("Events is required.");
    return Results.Ok(new { accepted = db.SaveEvents(batch) });
});

api.MapGet("/servers", (Db db) => db.GetServers());
api.MapGet("/tasks", (Db db) => db.GetTasks());
api.MapGet("/tasks/{id:long}", (long id, Db db) =>
    db.GetTask(id) is { } detail ? Results.Ok(detail) : Results.NotFound());

app.Run();
