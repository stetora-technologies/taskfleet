using TaskFleet.Server;
using TaskFleet.Shared;

// --test-alert is a verb, not a setting: take it out before the configuration reads the arguments.
var testAlert = args.Contains("--test-alert");
args = args.Where(a => a != "--test-alert").ToArray();

// Anchor everything to the exe's folder: a Windows service starts in C:\Windows\System32.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.Services.AddWindowsService(o => o.ServiceName = "TaskFleet Server");

var settings = builder.Configuration.GetSection("TaskFleet").Get<ServerSettings>() ?? new ServerSettings();
var problem = ApiKeys.Problem(settings) is { } keyProblem
    ? keyProblem + " Agents and the dashboard use these keys to authenticate."
    : AlertConfig.Problem(settings.WebhookUrl, settings.Email.Host, settings.Email.Port, settings.Email.From, settings.Email.To);
if (problem is not null)
{
    // The test switch is run by hand: one line, not a stack trace. The service refuses to start.
    if (testAlert) { Console.WriteLine(problem); return 1; }
    throw new InvalidOperationException(problem);
}

var channels = Channels.From(settings);
if (testAlert) return await TestAlert();

var dbPath = Path.IsPathRooted(settings.DatabasePath)
    ? settings.DatabasePath
    : Path.Combine(AppContext.BaseDirectory, settings.DatabasePath);

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(new Db(dbPath));
builder.Services.AddHostedService<Pruner>();
builder.Services.AddSingleton(channels);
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
return 0;

// One sample failure through every configured channel. Prints a line per channel; exit 1 if any failed.
async Task<int> TestAlert()
{
    if (channels.Count == 0)
    {
        Console.WriteLine("No alert channel is configured. Set TaskFleet:Email:Host or TaskFleet:WebhookUrl.");
        return 1;
    }
    var now = DateTime.UtcNow;
    var facts = new AlertFacts(AlertKind.TaskFailing, 0, "WIN-SRV01", @"\Ops\NightlyExport", null,
        "Action exited with code 1", 1, now, string.IsNullOrWhiteSpace(settings.PublicUrl) ? null : settings.PublicUrl.TrimEnd('/') + "/#task=1");
    var content = AlertText.TaskFailing(facts.Server, facts.TaskPath!, now, facts.Note, facts.Url);
    var sample = new AlertRow(0, facts.Kind, content.Subject, content.Body, facts.ToJson(0, content));

    var ok = true;
    foreach (var channel in channels)
    {
        try
        {
            var note = await channel.SendAsync(sample, CancellationToken.None);
            Console.WriteLine(note is null ? $"{channel.Name}: sent" : $"{channel.Name}: sent, {note}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{channel.Name}: {ex.Message}");
            ok = false;
        }
    }
    return ok ? 0 : 1;
}
