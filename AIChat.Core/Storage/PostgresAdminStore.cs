using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;

namespace AIChat;

public sealed partial class PostgresAdminStore(PostgresDatabase database, IMemoryCache? cache = null)
{
    public const string SuperAdminRole = "super_admin";
    public const string ShopOwnerRole = "shop_owner";
    private const int Pbkdf2Iterations = 100_000;
    private static readonly TimeSpan UserCacheTtl = TimeSpan.FromSeconds(15);

    private static string UserCacheKey(Guid id) => $"admin:user:{id:N}";
    private static string CountCacheKey => "admin:user:has_any";

    private void InvalidateUser(Guid id)
    {
        cache?.Remove(UserCacheKey(id));
        cache?.Remove(CountCacheKey);
    }

    public static bool TryNormalizeUsername(string? raw, out string normalized)
    {
        normalized = (raw ?? "").Trim().ToLowerInvariant();
        return UsernameRegex().IsMatch(normalized);
    }

    public static string NormalizeRole(string? raw) =>
        string.Equals(raw?.Trim(), ShopOwnerRole, StringComparison.OrdinalIgnoreCase)
            ? ShopOwnerRole
            : SuperAdminRole;

    public static string HashPassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 6 || password.Length > 200)
            throw new ArgumentException("Mật khẩu phải từ 6 đến 200 ký tự.", nameof(password));

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Pbkdf2Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string? password, string? storedHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(storedHash)) return false;
        string[] parts = storedHash.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256") return false;
        if (!int.TryParse(parts[1], out int iterations) || iterations < 10_000) return false;

        try
        {
            byte[] salt = Convert.FromBase64String(parts[2]);
            byte[] expected = Convert.FromBase64String(parts[3]);
            byte[] actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public async Task<bool> HasAnyUsersAsync(CancellationToken token)
    {
        if (cache is not null && cache.TryGetValue(CountCacheKey, out bool cached))
            return cached;

        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var cmd = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM admin_users)", conn);
        bool exists = await cmd.ExecuteScalarAsync(token) is true;
        cache?.Set(CountCacheKey, exists, UserCacheTtl);
        return exists;
    }

    public async Task<List<AdminUserDto>> ListAsync(CancellationToken token)
    {
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, username, display_name, role, site_keys, is_active, token_version, updated_at, last_login_at
            FROM admin_users
            ORDER BY created_at ASC
            """, conn);

        var users = new List<AdminUserDto>();
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            users.Add(ReadUserRow(reader));
        }
        return users;
    }

    public async Task<AdminUserDto?> GetByIdAsync(Guid id, CancellationToken token)
    {
        if (cache is not null && cache.TryGetValue(UserCacheKey(id), out AdminUserDto? cached))
            return cached;

        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, username, display_name, role, site_keys, is_active, token_version, updated_at, last_login_at
            FROM admin_users
            WHERE id = $1
            """, conn);
        cmd.Parameters.AddWithValue(id);

        await using var reader = await cmd.ExecuteReaderAsync(token);
        var user = await reader.ReadAsync(token) ? ReadUserRow(reader) : null;
        if (user is not null) cache?.Set(UserCacheKey(id), user, UserCacheTtl);
        return user;
    }

    public async Task<AdminUserDto?> AuthenticateAsync(string? username, string? password, CancellationToken token)
    {
        if (!TryNormalizeUsername(username, out string normalized) || string.IsNullOrEmpty(password))
            return null;

        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, username, display_name, role, site_keys, is_active, token_version, updated_at, last_login_at, password_hash
            FROM admin_users
            WHERE username = $1
            """, conn);
        cmd.Parameters.AddWithValue(normalized);

        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;

        var user = ReadUserRow(reader);
        string passwordHash = reader.GetString(9);
        await reader.CloseAsync();

        if (!user.IsActive || !VerifyPassword(password, passwordHash))
            return null;

        await using var loginCmd = new NpgsqlCommand(
            "UPDATE admin_users SET last_login_at = NOW() WHERE id = $1", conn);
        loginCmd.Parameters.AddWithValue(user.Id);
        await loginCmd.ExecuteNonQueryAsync(token);

        InvalidateUser(user.Id);
        return await GetByIdAsync(user.Id, token);
    }

    public async Task<AdminUserDto> CreateUserAsync(CreateAdminUserRequest request, CancellationToken token)
    {
        if (!TryNormalizeUsername(request.Username, out string username))
            throw new ArgumentException("Tên đăng nhập chỉ gồm 3-63 ký tự thường a-z, 0-9, '.', '-' hoặc '_'.", nameof(request));

        string displayName = (request.DisplayName ?? "").Trim();
        if (displayName.Length > 120)
            throw new ArgumentException("Tên hiển thị tối đa 120 ký tự.", nameof(request));
        if (displayName.Length == 0) displayName = username;

        string passwordHash = HashPassword(request.Password ?? "");
        string role = NormalizeRole(request.Role);
        string[] siteKeys = NormalizeSiteKeys(request.SiteKeys);

        var id = Guid.NewGuid();
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        try
        {
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO admin_users (id, username, display_name, password_hash, role, site_keys, is_active, token_version)
                VALUES ($1, $2, $3, $4, $5, $6::jsonb, TRUE, 1)
                """, conn);
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(username);
            cmd.Parameters.AddWithValue(displayName);
            cmd.Parameters.AddWithValue(passwordHash);
            cmd.Parameters.AddWithValue(role);
            cmd.Parameters.Add(new NpgsqlParameter
            {
                Value = JsonSerializer.Serialize(siteKeys, JsonSerializerOptions.Web),
                NpgsqlDbType = NpgsqlDbType.Jsonb
            });
            await cmd.ExecuteNonQueryAsync(token);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new InvalidOperationException($"Tài khoản '{username}' đã tồn tại.");
        }

        InvalidateUser(id);
        return (await GetByIdAsync(id, token))!;
    }

    public async Task<AdminUserDto?> UpdateUserAsync(Guid id, UpdateAdminUserRequest request, CancellationToken token)
    {
        var existing = await GetByIdAsync(id, token);
        if (existing is null) return null;

        string displayName = request.DisplayName is null ? existing.DisplayName : request.DisplayName.Trim();
        if (displayName.Length > 120)
            throw new ArgumentException("Tên hiển thị tối đa 120 ký tự.", nameof(request));
        if (displayName.Length == 0) displayName = existing.Username;

        string role = request.Role is null ? existing.Role : NormalizeRole(request.Role);
        string[] siteKeys = request.SiteKeys is null ? existing.SiteKeys : NormalizeSiteKeys(request.SiteKeys);
        bool isActive = request.IsActive ?? existing.IsActive;
        string? newPasswordHash = string.IsNullOrEmpty(request.NewPassword) ? null : HashPassword(request.NewPassword);

        if (existing.Role == SuperAdminRole && (!isActive || role != SuperAdminRole))
        {
            int activeSupers = await CountActiveSuperAdminsAsync(token);
            if (activeSupers <= 1)
                throw new InvalidOperationException("Không thể vô hiệu hóa hoặc hạ quyền Super Admin cuối cùng.");
        }

        bool bumpVersion = newPasswordHash is not null || !isActive || role != existing.Role
            || !existing.SiteKeys.SequenceEqual(siteKeys, StringComparer.OrdinalIgnoreCase);

        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE admin_users
            SET display_name = $2,
                role = $3,
                site_keys = $4::jsonb,
                is_active = $5,
                password_hash = COALESCE($6, password_hash),
                token_version = CASE WHEN $7 THEN token_version + 1 ELSE token_version END,
                updated_at = NOW()
            WHERE id = $1
            """, conn);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(displayName);
        cmd.Parameters.AddWithValue(role);
        cmd.Parameters.Add(new NpgsqlParameter
        {
            Value = JsonSerializer.Serialize(siteKeys, JsonSerializerOptions.Web),
            NpgsqlDbType = NpgsqlDbType.Jsonb
        });
        cmd.Parameters.AddWithValue(isActive);
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)newPasswordHash ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        cmd.Parameters.AddWithValue(bumpVersion);
        await cmd.ExecuteNonQueryAsync(token);

        InvalidateUser(id);
        return await GetByIdAsync(id, token);
    }

    public async Task<bool> DeleteUserAsync(Guid id, CancellationToken token)
    {
        var existing = await GetByIdAsync(id, token);
        if (existing is null) return false;
        if (existing.Role == SuperAdminRole && existing.IsActive && await CountActiveSuperAdminsAsync(token) <= 1)
            throw new InvalidOperationException("Không thể xóa Super Admin đang hoạt động cuối cùng.");

        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var cmd = new NpgsqlCommand("DELETE FROM admin_users WHERE id = $1", conn);
        cmd.Parameters.AddWithValue(id);
        int affected = await cmd.ExecuteNonQueryAsync(token);
        InvalidateUser(id);
        return affected > 0;
    }

    private async Task<int> CountActiveSuperAdminsAsync(CancellationToken token)
    {
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(
            "SELECT COUNT(*)::int FROM admin_users WHERE role = 'super_admin' AND is_active = TRUE", conn);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(token));
    }

    private static string[] NormalizeSiteKeys(IEnumerable<string?>? raw)
    {
        var result = new List<string>();
        foreach (string? item in raw ?? [])
        {
            if (PostgresShopStore.TryNormalizeSiteKey(item, out string normalized)
                && !result.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(normalized);
            }
        }
        return result.ToArray();
    }

    private static AdminUserDto ReadUserRow(NpgsqlDataReader reader)
    {
        string[] siteKeys = [];
        if (!reader.IsDBNull(4))
            siteKeys = JsonSerializer.Deserialize<string[]>(reader.GetString(4), JsonSerializerOptions.Web) ?? [];

        return new AdminUserDto(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            siteKeys,
            reader.GetBoolean(5),
            reader.GetInt32(6),
            reader.GetFieldValue<DateTimeOffset>(7),
            reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8));
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{2,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex UsernameRegex();
}

public sealed record AdminUserDto(
    Guid Id,
    string Username,
    string DisplayName,
    string Role,
    string[] SiteKeys,
    bool IsActive,
    int TokenVersion,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastLoginAt);

public sealed record CreateAdminUserRequest(
    string Username,
    string Password,
    string? DisplayName = null,
    string? Role = null,
    string[]? SiteKeys = null);

public sealed record UpdateAdminUserRequest(
    string? DisplayName = null,
    string? Role = null,
    string[]? SiteKeys = null,
    bool? IsActive = null,
    string? NewPassword = null);
