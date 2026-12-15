using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;
using XHealth.Api.Auth;
using XHealth.Api.Endpoints;
using XHealth.Api.Middleware;
using XHealth.Api.Realtime;
using XHealth.Api.Workers;
using XHealth.Application;
using XHealth.Application.Abstractions;
using XHealth.Application.Maintenance;
using XHealth.Application.Options;
using XHealth.Infrastructure;
using XHealth.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);
var maxBodyBytes = builder.Configuration.GetValue(
    "Ingest:MaxBodyBytes", 2_097_152);

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = maxBodyBytes;
});

builder.Services.AddXHealthApplication();
builder.Services.Configure<IngestOptions>(builder.Configuration.GetSection(IngestOptions.SectionName));
builder.Services.Configure<RetentionOptions>(builder.Configuration.GetSection(RetentionOptions.SectionName));
builder.Services.Configure<AlertingOptions>(builder.Configuration.GetSection(AlertingOptions.SectionName));
builder.Services.AddXHealthInfrastructure(builder.Configuration);
builder.Services.AddXHealthAuthentication();
builder.Services.AddSignalR();
builder.Services.AddSingleton<IRealtimePublisher, SignalRRealtimePublisher>();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
});

var ingestLimit = builder.Configuration.GetValue("RateLimit:IngestPerMinutePerHost", 20);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("ingest-per-host", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirst("host_id")?.Value ?? "unauthenticated",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, ingestLimit),
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.OnRejected = async (rejection, cancellationToken) =>
    {
        rejection.HttpContext.Response.ContentType = "application/problem+json";
        await rejection.HttpContext.Response.WriteAsJsonAsync(
            new Microsoft.AspNetCore.Mvc.ProblemDetails
            {
                Status = StatusCodes.Status429TooManyRequests,
                Title = "Ingest request rate limit exceeded.",
                Type = "about:blank"
            },
            cancellationToken: cancellationToken);
    };
});

builder.Services.AddHostedService<HostDownWorker>();
builder.Services.AddHostedService<NotificationWorker>();
builder.Services.AddHostedService<PartitionMaintenanceWorker>();

var app = builder.Build();
app.UseMiddleware<ProblemDetailsExceptionMiddleware>();
app.UseMiddleware<RequestBodyLimitMiddleware>(maxBodyBytes);
app.UseHttpsRedirection();
app.UseRouting();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

app.MapAuthEndpoints();
app.MapIngestEndpoints();
app.MapHostsEndpoints();
app.MapAlertEndpoints();
app.MapChannelEndpoints();
app.MapHub<MetricsHub>("/hubs/metrics")
    .RequireAuthorization(AuthenticationSchemes.DashboardPolicy);
app.MapGet("/health", async (
    NpgsqlDataSource dataSource,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    try
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT 1;", connection);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is 1 or 1L
            ? Results.Ok(new { status = "healthy" })
            : Results.Json(new { status = "unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (NpgsqlException exception)
    {
        logger.LogWarning(exception, "Health check could not reach PostgreSQL.");
        return Results.Json(new { status = "unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).AllowAnonymous();

await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<Migrator>().MigrateAsync();
    await scope.ServiceProvider.GetRequiredService<MaintainPartitionsHandler>().HandleAsync();
}

await app.RunAsync();

public partial class Program { }
