using Meterist.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Meterist.Data;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers MeteristDbContext against a single SQLite file with
    /// TenantId-scoped tables — one database for all tenants, not one file
    /// per tenant, so cross-tenant queries (the consulting benchmarking use
    /// case) stay possible. See docs/architecture.md §7.
    /// </summary>
    public static IServiceCollection AddMeteristData(
        this IServiceCollection services,
        string? databasePath = null)
    {
        var path = databasePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Meterist",
            "meterist.db");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        services.AddDbContext<MeteristDbContext>(options =>
            options.UseSqlite($"Data Source={path}"));

        services.AddScoped<IDailySpendRepository, EfDailySpendRepository>();
        services.AddScoped<IUserDailyUsageRepository, EfUserDailyUsageRepository>();
        services.AddScoped<IDailySpendBreakdownRepository, EfDailySpendBreakdownRepository>();
        services.AddScoped<IMemberRosterRepository, EfMemberRosterRepository>();
        services.AddScoped<IActivitySummaryRepository, EfActivitySummaryRepository>();
        services.AddScoped<ISpendLimitRepository, EfSpendLimitRepository>();
        services.AddScoped<IUserActivityRepository, EfUserActivityRepository>();
        services.AddScoped<ITurnRepository, EfTurnRepository>();
        services.AddScoped<IRawExtractionRepository, EfRawExtractionRepository>();
        services.AddScoped<IVendorRateConfigRepository, EfVendorRateConfigRepository>();

        return services;
    }
}
