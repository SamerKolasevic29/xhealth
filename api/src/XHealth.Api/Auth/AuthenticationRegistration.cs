using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace XHealth.Api.Auth;

public static class AuthenticationRegistration
{
    public static IServiceCollection AddXHealthAuthentication(this IServiceCollection services)
    {
        services
            .AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = AuthenticationSchemes.DashboardCookie;
                options.DefaultChallengeScheme = AuthenticationSchemes.DashboardCookie;
                options.DefaultSignInScheme = AuthenticationSchemes.DashboardCookie;
            })
            .AddCookie(AuthenticationSchemes.DashboardCookie, options =>
            {
                options.Cookie.Name = ".XHealth.Dashboard";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.LoginPath = "/api/v1/auth/login";
                options.SlidingExpiration = true;
                options.ExpireTimeSpan = TimeSpan.FromHours(12);
                options.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            })
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
                AuthenticationSchemes.AgentApiKey,
                _ => { });

        services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthenticationSchemes.AgentPolicy, policy =>
            {
                policy.AddAuthenticationSchemes(AuthenticationSchemes.AgentApiKey);
                policy.RequireAuthenticatedUser();
            });
            options.AddPolicy(AuthenticationSchemes.DashboardPolicy, policy =>
            {
                policy.AddAuthenticationSchemes(AuthenticationSchemes.DashboardCookie);
                policy.RequireAuthenticatedUser();
            });
        });

        return services;
    }
}
