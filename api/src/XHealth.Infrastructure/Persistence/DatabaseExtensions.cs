using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace XHealth.Infrastructure.Persistence;

public static class DatabaseExtensions
{
    public static IServiceCollection AddXHealthDatabase(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Postgres");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("ConnectionStrings:Postgres must be configured.");
        }

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var passwordFile = configuration["Postgres:PasswordFile"];
        if (!string.IsNullOrWhiteSpace(passwordFile))
        {
            if (!File.Exists(passwordFile))
            {
                throw new FileNotFoundException("The configured PostgreSQL password file was not found.", passwordFile);
            }

            var password = File.ReadAllText(passwordFile).Trim();
            if (password.Length == 0)
            {
                throw new InvalidDataException("The configured PostgreSQL password file is empty.");
            }

            builder.Password = password;
        }

        var resolvedConnectionString = builder.ConnectionString;
        services.AddSingleton(new DatabaseConnectionSettings(resolvedConnectionString));
        services.AddSingleton(_ => new NpgsqlDataSourceBuilder(resolvedConnectionString).Build());
        services.AddScoped<DbSession>();
        services.AddScoped<XHealth.Application.Abstractions.IUnitOfWork>(
            provider => provider.GetRequiredService<DbSession>());

        if (Interlocked.Exchange(ref DapperConfiguration.Initialized, 1) == 0)
        {
            DefaultTypeMap.MatchNamesWithUnderscores = true;
        }

        return services;
    }

    private static class DapperConfiguration
    {
        public static int Initialized;
    }
}
