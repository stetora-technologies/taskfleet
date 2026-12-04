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
if (ApiKeys.Problem(settings) is { } problem)
    throw new InvalidOperationException(problem + " Agents and the dashboard use these keys to authenticate.");

var dbPath = Path.IsPathRooted(settings.DatabasePath)
    ? settings.DatabasePath
    : Path.Combine(AppContext.BaseDirectory, settings.DatabasePath);

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(new Db(dbPath));
builder.Services.AddHostedService<Pruner>();
builder.Services.AddSingleton(Channels.From(settings));
builder.Services.AddHostedService<Alerter>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

// Every call under /api carries a key. Checked here, before routing reads any body, so a bad
// key never costs a parse and an unauthenticated caller learns nothing about the payload.
var keys = new ApiKeys(settings);
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api") &&
        !keys.Allows(ApiKeys.RoleFor(context.Request.Path), context.Request.Headers[Wire.ApiKeyHeader]))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    await next(context);
});

var api = app.MapGroup("/api");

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

api.MapGet("/servers", (Db db) => db.GetServers(TimeSpan.FromMinutes(Math.Max(1, settings.QuietAfterMinutes))));
api.MapGet("/tasks", (Db db) => db.GetTasks());
api.MapGet("/tasks/{id:long}", (long id, Db db) =>
    db.GetTask(id) is { } detail ? Results.Ok(detail) : Results.NotFound());

app.Run();
