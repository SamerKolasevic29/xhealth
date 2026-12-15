using XHealth.Api.Auth;
using XHealth.Api.Contracts;
using XHealth.Application.Abstractions;
using XHealth.Application.Alerts;
using XHealth.Domain.Alerting;

namespace XHealth.Api.Endpoints;

public static class AlertsEndpoints
{
    public static void MapAlertEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1")
            .RequireAuthorization(AuthenticationSchemes.DashboardPolicy);

        group.MapGet("/alerts", async (
            Guid? host,
            string? state,
            DateTimeOffset? from,
            DateTimeOffset? to,
            GetAlertsHandler handler,
            CancellationToken cancellationToken) =>
        {
            if (from is not null && to is not null && to <= from)
            {
                return Results.Problem(
                    title: "The 'to' time must be later than 'from'.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (!TryParseState(state, out var alertState))
            {
                return Results.Problem(
                    title: "Unsupported alert state.",
                    detail: "Use firing, resolved, or ok.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var alerts = await handler.HandleAsync(
                new AlertQuery(host, alertState, from, to), cancellationToken);
            return Results.Ok(alerts.Select(AlertResponse.From).ToArray());
        });

        group.MapGet("/alert-rules", async (
            GetAlertRulesHandler handler,
            CancellationToken cancellationToken) =>
        {
            var rules = await handler.HandleAsync(cancellationToken);
            return Results.Ok(rules.Select(AlertRuleResponse.From).ToArray());
        });

        group.MapPut("/alert-rules", async (
            AlertRuleRequest request,
            UpsertAlertRuleHandler handler,
            CancellationToken cancellationToken) =>
        {
            if (!TryParseMetric(request.Metric, out var metric))
            {
                return Results.Problem(
                    title: "Unsupported alert metric.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (request.ConsecutiveSamples < 1
                || request.Hysteresis < 0
                || request.CooldownSeconds < 0
                || (metric != MetricKind.HostDown
                    && request.Threshold is not null and (< 1 or > 100))
                || (metric == MetricKind.HostDown && request.Threshold is < 1))
            {
                return Results.Problem(
                    title: "Alert rule values are outside the allowed range.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var rule = await handler.HandleAsync(
                new AlertRuleWrite(
                    request.HostId,
                    metric,
                    request.Threshold,
                    request.ConsecutiveSamples,
                    request.Hysteresis,
                    request.CooldownSeconds,
                    request.Enabled),
                cancellationToken);
            return Results.Ok(AlertRuleResponse.From(rule));
        });
    }

    private static bool TryParseState(string? state, out AlertStatus? parsed)
    {
        parsed = state?.ToLowerInvariant() switch
        {
            null or "" => null,
            "firing" => AlertStatus.Firing,
            "resolved" or "ok" => AlertStatus.Ok,
            _ => (AlertStatus?)null
        };
        return state is null or "" || parsed is not null;
    }

    private static bool TryParseMetric(string? value, out MetricKind metric)
    {
        metric = value?.ToLowerInvariant() switch
        {
            "cpu" => MetricKind.Cpu,
            "ram" => MetricKind.Ram,
            "disk" => MetricKind.Disk,
            "host_down" => MetricKind.HostDown,
            _ => (MetricKind)(-1)
        };
        return Enum.IsDefined(metric);
    }
}
