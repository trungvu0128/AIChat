using Microsoft.Extensions.Configuration;

namespace AIChat;

internal static class AppSettings
{
    private static readonly IConfigurationRoot Configuration = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true)
        .AddUserSecrets<Program>(optional: true)
        .AddEnvironmentVariables()
        .Build();

    public static string? Get(string key, string environmentAlias, string? legacyKey = null)
    {
        return Environment.GetEnvironmentVariable(environmentAlias)
            ?? (legacyKey is null ? null : Configuration[legacyKey])
            ?? Configuration[key];
    }

    public static string? CatalogPath
    {
        get
        {
            string? environmentPath = Environment.GetEnvironmentVariable("AICHAT_CATALOG_PATH");
            if (environmentPath is not null)
            {
                return string.IsNullOrWhiteSpace(environmentPath) ? null : Path.GetFullPath(environmentPath);
            }

            string? path = Configuration["Catalog:Path"];
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path, AppContext.BaseDirectory);
        }
    }
}
