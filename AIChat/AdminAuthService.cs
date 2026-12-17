using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace AIChat;

public sealed record AdminPrincipal(
    Guid? Id,
    string Username,
    string DisplayName,
    string Role,
    string[] SiteKeys);

public sealed record AdminSessionState(
    bool Enabled,
    bool Authenticated,
    bool HasUsers,
    bool HasAdminKey,
    AdminPrincipal? User);

/// <summary>
/// Admin authentication backed by PostgreSQL admin_users (PBKDF2) and/or fallback Admin:Key,
/// using HMAC-SHA256 signed HttpOnly cookies (v2 for DB users, v1 for Admin:Key).
/// </summary>
public sealed class AdminAuthService(SecurityOptions options, PostgresAdminStore? adminStore = null)
{
    public const string CookieName = "nova_admin_session";
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(7);

    public bool HasAdminKey => options.AdminAuthEnabled;

    public bool VerifyKey(string? candidate) =>
        HasAdminKey && candidate is not null && FixedTimeEquals(candidate, options.AdminKey!);

    public string CreateKeyToken(DateTimeOffset now)
    {
        long expiry = now.Add(SessionLifetime).ToUnixTimeSeconds();
        string payload = $"v1.{expiry.ToString(CultureInfo.InvariantCulture)}";
        return $"{payload}.{Sign(payload)}";
    }

    public string CreateUserToken(AdminUserDto user, DateTimeOffset now)
    {
        long expiry = now.Add(SessionLifetime).ToUnixTimeSeconds();
        string payload = $"v2.{user.Id:N}.{user.TokenVersion.ToString(CultureInfo.InvariantCulture)}.{expiry.ToString(CultureInfo.InvariantCulture)}";
        return $"{payload}.{Sign(payload)}";
    }

    public bool TryValidateKeyToken(string? token, DateTimeOffset now) =>
        TryValidateKeyToken(token, now, out _);

    public bool TryValidateKeyToken(string? token, DateTimeOffset now, out long expiryUnixSeconds)
    {
        expiryUnixSeconds = 0;
        if (!HasAdminKey || string.IsNullOrWhiteSpace(token)) return false;
        string[] parts = token.Split('.');
        if (parts.Length != 3 || parts[0] != "v1") return false;
        if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out expiryUnixSeconds)) return false;
        if (expiryUnixSeconds < now.ToUnixTimeSeconds()) return false;
        return FixedTimeEquals(parts[2], Sign($"{parts[0]}.{parts[1]}"));
    }

    public bool TryParseUserToken(string? token, DateTimeOffset now, out Guid userId, out int tokenVersion) =>
        TryParseUserToken(token, now, out userId, out tokenVersion, out _);

    public bool TryParseUserToken(string? token, DateTimeOffset now, out Guid userId, out int tokenVersion, out long expiryUnixSeconds)
    {
        userId = Guid.Empty;
        tokenVersion = 0;
        expiryUnixSeconds = 0;
        if (string.IsNullOrWhiteSpace(token)) return false;
        string[] parts = token.Split('.');
        if (parts.Length != 5 || parts[0] != "v2") return false;
        if (!Guid.TryParseExact(parts[1], "N", out userId)) return false;
        if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out tokenVersion)) return false;
        if (!long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out expiryUnixSeconds)) return false;
        if (expiryUnixSeconds < now.ToUnixTimeSeconds()) return false;
        return FixedTimeEquals(parts[4], Sign($"{parts[0]}.{parts[1]}.{parts[2]}.{parts[3]}"));
    }

    public async Task<AdminSessionState> ResolveSessionAsync(HttpContext http, CancellationToken token)
    {
        bool hasUsers = false;
        if (adminStore is not null)
        {
            try { hasUsers = await adminStore.HasAnyUsersAsync(token); }
            catch { hasUsers = false; }
        }

        bool enabled = HasAdminKey || hasUsers;
        if (!enabled)
            return new(Enabled: false, Authenticated: true, HasUsers: hasUsers, HasAdminKey: false, User: null);

        string authorization = http.Request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            && VerifyKey(authorization["Bearer ".Length..].Trim()))
        {
            return new(true, true, hasUsers, HasAdminKey,
                new AdminPrincipal(null, "admin-key", "Admin Key", PostgresAdminStore.SuperAdminRole, []));
        }

        if (http.Request.Cookies.TryGetValue(CookieName, out string? cookie))
        {
            var now = DateTimeOffset.UtcNow;
            long renewThresholdSeconds = (long)(SessionLifetime.TotalSeconds / 2);
            if (adminStore is not null && TryParseUserToken(cookie, now, out Guid userId, out int tokenVersion, out long userExpiry))
            {
                try
                {
                    var dbUser = await adminStore.GetByIdAsync(userId, token);
                    if (dbUser is { IsActive: true } && dbUser.TokenVersion == tokenVersion)
                    {
                        if (!http.Response.HasStarted && userExpiry - now.ToUnixTimeSeconds() < renewThresholdSeconds)
                            SignInUser(http, dbUser);
                        return new(true, true, hasUsers, HasAdminKey,
                            new AdminPrincipal(dbUser.Id, dbUser.Username, dbUser.DisplayName, dbUser.Role, dbUser.SiteKeys));
                    }
                }
                catch { /* DB lookup failure leaves session unauthenticated. */ }
            }

            if (TryValidateKeyToken(cookie, now, out long keyExpiry))
            {
                if (!http.Response.HasStarted && keyExpiry - now.ToUnixTimeSeconds() < renewThresholdSeconds)
                    SignInKey(http);
                return new(true, true, hasUsers, HasAdminKey,
                    new AdminPrincipal(null, "admin-key", "Admin Key", PostgresAdminStore.SuperAdminRole, []));
            }
        }

        return new(true, false, hasUsers, HasAdminKey, User: null);
    }

    public static bool IsSuperAdmin(AdminSessionState session) =>
        !session.Enabled || string.Equals(session.User?.Role, PostgresAdminStore.SuperAdminRole, StringComparison.OrdinalIgnoreCase);

    public static bool CanAccessShop(AdminSessionState session, string? siteKey)
    {
        if (IsSuperAdmin(session)) return true;
        if (string.IsNullOrWhiteSpace(siteKey)) return false;
        return session.User?.SiteKeys.Contains(siteKey.Trim(), StringComparer.OrdinalIgnoreCase) == true;
    }

    public void SignInKey(HttpContext http) => WriteCookie(http, CreateKeyToken(DateTimeOffset.UtcNow));

    public void SignInUser(HttpContext http, AdminUserDto user) => WriteCookie(http, CreateUserToken(user, DateTimeOffset.UtcNow));

    public void SignOut(HttpContext http) =>
        http.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/" });

    private void WriteCookie(HttpContext http, string value)
    {
        http.Response.Cookies.Append(CookieName, value, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = http.Request.IsHttps,
            MaxAge = SessionLifetime,
            Path = "/"
        });
    }

    private string Sign(string payload)
    {
        string secret = options.AdminKey
            ?? PostgresDatabase.ConfiguredConnectionString()
            ?? "nova-local-session-secret";
        byte[] key = SHA256.HashData(Encoding.UTF8.GetBytes("nova-admin-session:" + secret));
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(payload)));
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        byte[] a = SHA256.HashData(Encoding.UTF8.GetBytes(left));
        byte[] b = SHA256.HashData(Encoding.UTF8.GetBytes(right));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
