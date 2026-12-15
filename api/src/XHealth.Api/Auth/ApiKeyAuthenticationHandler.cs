using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using XHealth.Application.Abstractions;

namespace XHealth.Api.Auth;

public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IHostRepository hosts,
    IApiKeyHasher apiKeyHasher)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var authorization = Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(authorization))
        {
            return AuthenticateResult.NoResult();
        }

        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.Fail("Invalid authorization scheme.");
        }

        var token = authorization["Bearer ".Length..].Trim();
        const int prefixLength = 8;
        const int tokenPrefixLength = 3;
        const int delimiterIndex = tokenPrefixLength + prefixLength;
        const int secretStartIndex = delimiterIndex + 1;
        if (token.Length <= secretStartIndex
            || !token.StartsWith("xh_", StringComparison.Ordinal)
            || token[delimiterIndex] != '_')
        {
            return AuthenticateResult.Fail("Invalid API key.");
        }

        var prefix = token.Substring(tokenPrefixLength, prefixLength);
        var secret = token[secretStartIndex..];
        var host = await hosts.FindByKeyPrefixAsync(prefix, Context.RequestAborted);
        if (host is null || !apiKeyHasher.Verify(secret, host.ApiKeyHash))
        {
            return AuthenticateResult.Fail("Invalid API key.");
        }

        var claims = new[]
        {
            new Claim("host_id", host.Id.ToString()),
            new Claim(ClaimTypes.NameIdentifier, host.Id.ToString())
        };
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }
}
