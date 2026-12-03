using Microsoft.Extensions.Options;
using TaskFleet.Agent;
using TaskFleet.Shared;

// A Windows service starts in C:\Windows\System32, so anchor config lookup to the exe's folder.
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.Services.AddWindowsService(o => o.ServiceName = "TaskFleet Agent");

builder.Services
    .AddOptions<AgentOptions>()
    .Bind(builder.Configuration.GetSection("Agent"))
    .Validate(o => Uri.TryCreate(o.ServerUrl, UriKind.Absolute, out _), "Agent:ServerUrl must be a full URL.")
    .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Agent:ApiKey is required.")
    .ValidateOnStart();

builder.Services.AddSingleton<StateStore>();
builder.Services.AddSingleton<TaskInventory>();
builder.Services.AddSingleton<EventTailer>();

// One long-lived HttpClient for the life of the service. Connections are recycled every few
// minutes so a DNS change for the server is picked up without restarting the agent.
builder.Services.AddSingleton(services =>
{
    var options = services.GetRequiredService<IOptions<AgentOptions>>().Value;
    var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        BaseAddress = new Uri(options.ServerUrl.TrimEnd('/') + "/"),
        Timeout = TimeSpan.FromSeconds(30),
    };
    http.DefaultRequestHeaders.Add(Wire.ApiKeyHeader, options.ApiKey);
    return new ServerClient(http);
});

builder.Services.AddHostedService<AgentWorker>();

builder.Build().Run();
