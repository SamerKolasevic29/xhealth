using XHealth.Api.Auth;
using XHealth.Api.Contracts;
using XHealth.Application.Abstractions;
using XHealth.Application.Alerts;

namespace XHealth.Api.Endpoints;

public static class ChannelsEndpoints
{
    public static void MapChannelEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/channels")
            .RequireAuthorization(AuthenticationSchemes.DashboardPolicy);

        group.MapGet("", async (
            GetNotificationChannelsHandler handler,
            CancellationToken cancellationToken) =>
        {
            var channels = await handler.HandleAsync(cancellationToken);
            return Results.Ok(channels.Select(NotificationChannelResponse.From).ToArray());
        });

        group.MapGet("/{id:long}", async (
            long id,
            GetNotificationChannelHandler handler,
            CancellationToken cancellationToken) =>
        {
            var channel = await handler.HandleAsync(id, cancellationToken);
            return channel is null
                ? Results.NotFound()
                : Results.Ok(NotificationChannelResponse.From(channel));
        });

        group.MapPost("", async (
            NotificationChannelRequest request,
            CreateNotificationChannelHandler handler,
            CancellationToken cancellationToken) =>
        {
            if (!TryToWrite(request, out var write))
            {
                return Results.Problem(
                    title: "Channel kind, name, and JSON config are required.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var channel = await handler.HandleAsync(write, cancellationToken);
            return Results.Created(
                $"/api/v1/channels/{channel.Id}",
                NotificationChannelResponse.From(channel));
        });

        group.MapPut("/{id:long}", async (
            long id,
            NotificationChannelRequest request,
            UpdateNotificationChannelHandler handler,
            CancellationToken cancellationToken) =>
        {
            if (!TryToWrite(request, out var write))
            {
                return Results.Problem(
                    title: "Channel kind, name, and JSON config are required.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var channel = await handler.HandleAsync(id, write, cancellationToken);
            return channel is null
                ? Results.NotFound()
                : Results.Ok(NotificationChannelResponse.From(channel));
        });

        group.MapDelete("/{id:long}", async (
            long id,
            DeleteNotificationChannelHandler handler,
            CancellationToken cancellationToken) =>
            await handler.HandleAsync(id, cancellationToken)
                ? Results.NoContent()
                : Results.NotFound());
    }

    private static bool TryToWrite(
        NotificationChannelRequest request,
        out NotificationChannelWrite write)
    {
        write = new NotificationChannelWrite(
            request.Kind ?? string.Empty,
            request.Name ?? string.Empty,
            request.Config.ValueKind == System.Text.Json.JsonValueKind.Undefined
                ? string.Empty
                : request.Config.GetRawText(),
            request.Enabled);
        return !string.IsNullOrWhiteSpace(write.Kind)
            && write.Kind == "webhook"
            && !string.IsNullOrWhiteSpace(write.Name)
            && request.Config.ValueKind == System.Text.Json.JsonValueKind.Object;
    }
}
