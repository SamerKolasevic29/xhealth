using XHealth.Api.Auth;
using XHealth.Api.Contracts;
using XHealth.Application.Hosts;
using XHealth.Domain.Alerting;

namespace XHealth.Api.Endpoints;

public static class HostsEndpoints
{
    public static void MapHostsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/hosts")
            .RequireAuthorization(AuthenticationSchemes.DashboardPolicy);

        group.MapGet("", async (
            GetHostsOverviewHandler handler,
            CancellationToken cancellationToken) =>
            Results.Ok(await handler.HandleAsync(cancellationToken)));

        group.MapGet("/{id:guid}", async (
            Guid id,
            GetHostDetailHandler handler,
            CancellationToken cancellationToken) =>
        {
            var detail = await handler.HandleAsync(id, cancellationToken);
            return detail is null
                ? Results.NotFound()
                : Results.Ok(HostDetailResponse.From(detail));
        });

        group.MapPost("", async (
            ProvisionHostRequest request,
            ProvisionHostHandler handler,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return Results.Problem(
                    title: "A host name is required.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var provisioned = await handler.HandleAsync(
                new ProvisionHostCommand(request.Name), cancellationToken);
            return Results.Created(
                $"/api/v1/hosts/{provisioned.Host.Id}",
                new ProvisionHostResponse(
                    HostSummaryResponse.From(provisioned.Host),
                    provisioned.ApiKey));
        });

        group.MapGet("/{id:guid}/metrics", GetMetricsAsync);
        group.MapGet("/{id:guid}/processes", GetProcessesAsync);
    }

    private static async Task<IResult> GetMetricsAsync(
        Guid id,
        DateTimeOffset from,
        DateTimeOffset to,
        string? bucket,
        XHealth.Application.Abstractions.IHostRepository hosts,
        XHealth.Application.Metrics.GetMetricsHandler handler,
        CancellationToken cancellationToken)
    {
        if (to <= from)
        {
            return Results.Problem(
                title: "The 'to' time must be later than 'from'.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (!TryParseBucket(bucket, out var bucketSize))
        {
            return Results.Problem(
                title: "Unsupported metrics bucket.",
                detail: "Use 30s, 1m, 5m, 30m, or 2h.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (await hosts.FindByIdAsync(id, cancellationToken) is null)
        {
            return Results.NotFound();
        }

        var result = await handler.HandleAsync(
            new XHealth.Application.Metrics.GetMetricsQuery(id, from, to, bucketSize),
            cancellationToken);
        return Results.Ok(result);
    }

    private static async Task<IResult> GetProcessesAsync(
        Guid id,
        DateTimeOffset? at,
        XHealth.Application.Abstractions.IHostRepository hosts,
        XHealth.Application.Metrics.GetProcessesHandler handler,
        CancellationToken cancellationToken)
    {
        if (await hosts.FindByIdAsync(id, cancellationToken) is null)
        {
            return Results.NotFound();
        }

        var processes = await handler.HandleAsync(
            new XHealth.Application.Metrics.GetProcessesQuery(id, at),
            cancellationToken);
        return processes is null ? Results.NotFound() : Results.Ok(processes);
    }

    private static bool TryParseBucket(string? value, out TimeSpan? bucket)
    {
        bucket = value switch
        {
            null or "" => null,
            "30s" => TimeSpan.FromSeconds(30),
            "1m" => TimeSpan.FromMinutes(1),
            "5m" => TimeSpan.FromMinutes(5),
            "30m" => TimeSpan.FromMinutes(30),
            "2h" => TimeSpan.FromHours(2),
            _ => TimeSpan.Zero
        };
        return bucket is null || bucket > TimeSpan.Zero;
    }

    private sealed record ProvisionHostRequest(string Name);
}
