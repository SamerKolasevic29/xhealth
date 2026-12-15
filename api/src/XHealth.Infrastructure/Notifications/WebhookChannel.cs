using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using XHealth.Application.Abstractions;

namespace XHealth.Infrastructure.Notifications;

public sealed class WebhookChannel(IHttpClientFactory httpClientFactory) : INotificationChannel
{
    public const string ClientName = "XHealth.Webhook";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public string Kind => "webhook";

    public async Task SendAsync(
        NotificationChannel channel,
        NotificationPayload payload,
        CancellationToken cancellationToken)
    {
        var settings = JsonSerializer.Deserialize<WebhookSettings>(channel.Config, JsonOptions)
            ?? throw new InvalidDataException("Webhook channel configuration must be a JSON object.");
        if (!Uri.TryCreate(settings.Url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            throw new InvalidDataException("Webhook URL must be an absolute HTTP or HTTPS URL.");
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new ByteArrayContent(body)
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        if (!string.IsNullOrWhiteSpace(settings.HeaderName) && settings.HeaderValue is not null)
        {
            request.Headers.TryAddWithoutValidation(settings.HeaderName, settings.HeaderValue);
        }

        if (!string.IsNullOrEmpty(settings.SigningSecret))
        {
            var signature = HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(settings.SigningSecret),
                body);
            request.Headers.TryAddWithoutValidation(
                "X-XHealth-Signature",
                $"sha256={Convert.ToHexStringLower(signature)}");
        }

        using var response = await httpClientFactory.CreateClient(ClientName)
            .SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private sealed record WebhookSettings(
        string Url,
        string? HeaderName,
        string? HeaderValue,
        string? SigningSecret);
}
