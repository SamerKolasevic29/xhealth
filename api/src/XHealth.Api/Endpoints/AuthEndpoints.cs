using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using XHealth.Api.Auth;

namespace XHealth.Api.Endpoints;

public sealed record LoginRequest(string Username, string Password);

public static class AuthEndpoints
{
    public static RouteGroupBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/auth");
        group.MapPost("/login", LoginAsync).AllowAnonymous();
        group.MapPost(
            "/logout",
            (Delegate)(Func<HttpContext, Task<IResult>>)LogoutAsync)
            .RequireAuthorization(AuthenticationSchemes.DashboardPolicy);
        return group;
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request,
        HttpContext context,
        IConfiguration configuration)
    {
        var expectedUsername = configuration["DashboardAuth:Username"] ?? "admin";
        var expectedPassword = configuration["DashboardAuth:Password"];
        var suppliedPassword = Encoding.UTF8.GetBytes(request.Password ?? string.Empty);
        var expectedPasswordBytes = Encoding.UTF8.GetBytes(expectedPassword ?? string.Empty);
        var passwordMatches = expectedPasswordBytes.Length > 0
            && CryptographicOperations.FixedTimeEquals(suppliedPassword, expectedPasswordBytes);
        if (!string.Equals(request.Username, expectedUsername, StringComparison.Ordinal) || !passwordMatches)
        {
            return Results.Problem(
                title: "Invalid username or password.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, expectedUsername),
            new Claim(ClaimTypes.Name, expectedUsername),
            new Claim(ClaimTypes.Role, "DashboardAdmin")
        };
        var principal = new ClaimsPrincipal(
            new ClaimsIdentity(claims, AuthenticationSchemes.DashboardCookie));
        await context.SignInAsync(AuthenticationSchemes.DashboardCookie, principal);
        return Results.NoContent();
    }

    private static async Task<IResult> LogoutAsync(HttpContext context)
    {
        await context.SignOutAsync(AuthenticationSchemes.DashboardCookie);
        return Results.NoContent();
    }
}
