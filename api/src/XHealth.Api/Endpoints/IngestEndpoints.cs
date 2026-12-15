using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using XHealth.Api.Auth;
using XHealth.Api.Contracts;
using XHealth.Application.Ingest;

namespace XHealth.Api.Endpoints;

public static class IngestEndpoints
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        MaxDepth = 32,
        AllowTrailingCommas = false
    };

    public static void MapIngestEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/ingest", HandleAsync)
            .RequireAuthorization(AuthenticationSchemes.AgentPolicy)
            .RequireRateLimiting("ingest-per-host");
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        IngestSamplesHandler handler)
    {
        var hostIdClaim = context.User.FindFirstValue("host_id");
        if (!Guid.TryParse(hostIdClaim, out var hostId))
        {
            return Results.Unauthorized();
        }

        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(
                context.Request.Body,
                DocumentOptions,
                context.RequestAborted);
        }
        catch (JsonException)
        {
            return BadRequest("Request body must contain valid JSON.");
        }

        using (document)
        {
            var elements = document.RootElement.ValueKind switch
            {
                JsonValueKind.Object => new[] { document.RootElement },
                JsonValueKind.Array => document.RootElement.EnumerateArray().ToArray(),
                _ => null
            };
            if (elements is null)
            {
                return BadRequest("The request body must be a JSON object or array of objects.");
            }

            var samples = new List<IngestSample>(elements.Length);
            foreach (var element in elements)
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    return BadRequest("Every ingest item must be a JSON object.");
                }

                try
                {
                    var contract = IngestSampleContract.Deserialize(element)
                        ?? throw new InvalidDataException("An ingest item could not be read.");
                    samples.Add(contract.ToApplication(hostId));
                }
                catch (Exception exception) when (
                    exception is JsonException or InvalidDataException or ArgumentOutOfRangeException)
                {
                    return BadRequest(exception.Message);
                }
            }

            var outcome = await handler.HandleAsync(
                new IngestSamplesCommand(hostId, samples),
                context.RequestAborted);
            return outcome switch
            {
                IngestOutcome.Processed processed => Results.Ok(new IngestResponse(
                    processed.Accepted, processed.Duplicates, processed.Rejected)),
                IngestOutcome.InvalidBatch invalid => BadRequest(invalid.Reason),
                IngestOutcome.HostNotFoundOrDisabled => Results.StatusCode(StatusCodes.Status403Forbidden),
                IngestOutcome.AgentIdMismatch => Results.StatusCode(StatusCodes.Status403Forbidden),
                _ => Results.Problem(statusCode: StatusCodes.Status500InternalServerError)
            };
        }
    }

    private static IResult BadRequest(string detail) =>
        Results.Problem(
            title: "Invalid ingest payload.",
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest);

    private sealed record IngestResponse(int Accepted, int Duplicates, int Rejected);
}
