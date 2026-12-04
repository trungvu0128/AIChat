using System.Reflection;
using Microsoft.Extensions.Configuration;

namespace AIChat;

public static class AppSettings
{
    private static readonly IConfigurationRoot Configuration = BuildConfiguration();

    private static IConfigurationRoot BuildConfiguration()
    {
        var builder = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true);
        if (Assembly.GetEntryAssembly() is { } entry)
        {
            builder.AddUserSecrets(entry, optional: true);
        }
        return builder.AddEnvironmentVariables().Build();
    }

    public static string? Get(string key, string environmentAlias, string? legacyKey = null)
    {
        return Environment.GetEnvironmentVariable(environmentAlias)
            ?? (legacyKey is null ? null : Configuration[legacyKey])
            ?? Configuration[key];
    }

    public static bool ShowroomDemo => string.Equals(Get("Showroom:Demo", "AICHAT_SHOWROOM_DEMO"), "true", StringComparison.OrdinalIgnoreCase);
    public static string ExampleCatalogPath => Path.Combine(AppContext.BaseDirectory, "catalog.example.json");
    public static string ShowroomDemoCatalogPath => Path.Combine(AppContext.BaseDirectory, "catalog.showroom.json");

    public static string? CatalogPath
    {
        get
        {
            string? environmentPath = Environment.GetEnvironmentVariable("AICHAT_CATALOG_PATH");
            if (environmentPath is not null)
            {
                return string.IsNullOrWhiteSpace(environmentPath) ? null : Path.GetFullPath(environmentPath);
            }

            if (ShowroomDemo) return ShowroomDemoCatalogPath;

            string? path = Configuration["Catalog:Path"];
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path, AppContext.BaseDirectory);
        }
    }
}
