using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;

namespace AIChat;

public sealed partial class PostgresShopStore(PostgresDatabase database, Microsoft.Extensions.Caching.Memory.IMemoryCache? cache = null)
{
    private static readonly TimeSpan ShopCacheTtl = TimeSpan.FromSeconds(60);

    private static string CacheKey(string siteKey) => $"shop:meta:{siteKey}";

    private void Invalidate(string siteKey) => cache?.Remove(CacheKey(siteKey));

    public static string[] NormalizeAllowedOrigins(IEnumerable<string?>? raw) =>
        (raw ?? [])
            .Select(OriginValidator.NormalizePattern)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray();

    public static string SourceKeyFor(string siteKey) =>
        TryNormalizeSiteKey(siteKey, out string normalized)
            ? $"shop:{normalized}"
            : throw new ArgumentException("Mã shop (siteKey) chỉ gồm 2-63 ký tự thường a-z, 0-9, '-' hoặc '_'.", nameof(siteKey));

    public static bool TryNormalizeSiteKey(string? raw, out string normalized)
    {
        normalized = (raw ?? "").Trim().ToLowerInvariant();
        return SiteKeyRegex().IsMatch(normalized);
    }

    public async Task<List<ShopDto>> ListAsync(CancellationToken token)
    {
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);

        var shops = new List<ShopDto>();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT s.id,
                   s.site_key,
                   s.name,
                   s.industry,
                   s.domain_prompt,
                   s.attribute_keys,
                   s.updated_at,
                   COALESCE(stats.total_count, 0)::int,
                   COALESCE(stats.product_count, 0)::int,
                   COALESCE(stats.service_count, 0)::int,
                   COALESCE(stats.knowledge_count, 0)::int,
                   COALESCE(stats.categories, ARRAY[]::text[]),
                   s.widget_config,
                   s.allowed_origins
            FROM shops s
            LEFT JOIN LATERAL (
                SELECT COUNT(*) AS total_count,
                       COUNT(*) FILTER (WHERE record_kind = 'product') AS product_count,
                       COUNT(*) FILTER (WHERE record_kind = 'service') AS service_count,
                       COUNT(*) FILTER (WHERE record_kind = 'knowledge') AS knowledge_count,
                       ARRAY(
                           SELECT DISTINCT category
                           FROM catalog_entries c2
                           WHERE c2.source_key = 'shop:' || s.site_key
                             AND category <> ''
                           ORDER BY category
                       ) AS categories
                FROM catalog_entries c
                WHERE c.source_key = 'shop:' || s.site_key
            ) stats ON TRUE
            ORDER BY s.updated_at DESC
            """, conn);

        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            shops.Add(ReadShopRow(reader));
        }
        return shops;
    }

    public async Task<ShopDto?> GetBySiteKeyAsync(string siteKey, CancellationToken token)
    {
        if (!TryNormalizeSiteKey(siteKey, out string normalized)) return null;
        if (cache is not null && cache.TryGetValue(CacheKey(normalized), out ShopDto? cached) && cached is not null)
            return cached;

        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);

        await using var cmd = new NpgsqlCommand(
            """
            SELECT s.id,
                   s.site_key,
                   s.name,
                   s.industry,
                   s.domain_prompt,
                   s.attribute_keys,
                   s.updated_at,
                   COALESCE(stats.total_count, 0)::int,
                   COALESCE(stats.product_count, 0)::int,
                   COALESCE(stats.service_count, 0)::int,
                   COALESCE(stats.knowledge_count, 0)::int,
                   COALESCE(stats.categories, ARRAY[]::text[]),
                   s.widget_config,
                   s.allowed_origins
            FROM shops s
            LEFT JOIN LATERAL (
                SELECT COUNT(*) AS total_count,
                       COUNT(*) FILTER (WHERE record_kind = 'product') AS product_count,
                       COUNT(*) FILTER (WHERE record_kind = 'service') AS service_count,
                       COUNT(*) FILTER (WHERE record_kind = 'knowledge') AS knowledge_count,
                       ARRAY(
                           SELECT DISTINCT category
                           FROM catalog_entries c2
                           WHERE c2.source_key = 'shop:' || s.site_key
                             AND category <> ''
                           ORDER BY category
                       ) AS categories
                FROM catalog_entries c
                WHERE c.source_key = 'shop:' || s.site_key
            ) stats ON TRUE
            WHERE s.site_key = $1
            """, conn);
        cmd.Parameters.AddWithValue(normalized);

        await using var reader = await cmd.ExecuteReaderAsync(token);
        var shop = await reader.ReadAsync(token) ? ReadShopRow(reader) : null;
        if (shop is not null) cache?.Set(CacheKey(normalized), shop, ShopCacheTtl);
        return shop;
    }

    public async Task<ShopDto> UpsertShopAsync(UpsertShopRequest request, CancellationToken token)
    {
        if (!TryNormalizeSiteKey(request.SiteKey, out string siteKey))
            throw new ArgumentException("Mã shop (siteKey) chỉ gồm 2-63 ký tự thường a-z, 0-9, '-' hoặc '_'.", nameof(request));

        string name = (request.Name ?? "").Trim();
        if (name.Length is 0 or > 120)
            throw new ArgumentException("Tên shop phải từ 1 đến 120 ký tự.", nameof(request));

        string industry = string.IsNullOrWhiteSpace(request.Industry) ? "general" : request.Industry.Trim();
        if (industry.Length > 64)
            throw new ArgumentException("Ngành hàng tối đa 64 ký tự.", nameof(request));

        string domainPrompt = (request.DomainPrompt ?? "").Trim();
        if (domainPrompt.Length > 2_000)
            throw new ArgumentException("Hướng dẫn ngành hàng tối đa 2.000 ký tự.", nameof(request));

        string[] attrs = (request.AttributeKeys ?? [])
            .Select(k => k?.Trim())
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray()!;

        string[] allowedOrigins = NormalizeAllowedOrigins(request.AllowedOrigins);

        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO shops (id, site_key, name, industry, domain_prompt, attribute_keys, allowed_origins, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6::jsonb, $7::jsonb, NOW())
            ON CONFLICT (site_key) DO UPDATE SET
                name = EXCLUDED.name,
                industry = EXCLUDED.industry,
                domain_prompt = EXCLUDED.domain_prompt,
                allowed_origins = CASE WHEN $8 THEN EXCLUDED.allowed_origins ELSE shops.allowed_origins END,
                attribute_keys = CASE
                    WHEN jsonb_array_length(EXCLUDED.attribute_keys) > 0 THEN EXCLUDED.attribute_keys
                    ELSE shops.attribute_keys
                END,
                updated_at = NOW()
            """, conn);
        cmd.Parameters.AddWithValue(Guid.NewGuid());
        cmd.Parameters.AddWithValue(siteKey);
        cmd.Parameters.AddWithValue(name);
        cmd.Parameters.AddWithValue(industry);
        cmd.Parameters.AddWithValue(domainPrompt);
        cmd.Parameters.Add(new NpgsqlParameter
        {
            Value = JsonSerializer.Serialize(attrs, JsonSerializerOptions.Web),
            NpgsqlDbType = NpgsqlDbType.Jsonb
        });
        cmd.Parameters.Add(new NpgsqlParameter
        {
            Value = JsonSerializer.Serialize(allowedOrigins, JsonSerializerOptions.Web),
            NpgsqlDbType = NpgsqlDbType.Jsonb
        });
        cmd.Parameters.AddWithValue(request.AllowedOrigins is not null);
        await cmd.ExecuteNonQueryAsync(token);

        Invalidate(siteKey);
        return (await GetBySiteKeyAsync(siteKey, token))!;
    }

    public async Task<ShopDto?> UpdateWidgetConfigAsync(string siteKey, JsonElement widgetConfig, CancellationToken token)
    {
        if (!TryNormalizeSiteKey(siteKey, out string normalized))
            throw new ArgumentException("Mã shop (siteKey) chỉ gồm 2-63 ký tự thường a-z, 0-9, '-' hoặc '_'.", nameof(siteKey));
        if (widgetConfig.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Cấu hình widget phải là một JSON object.", nameof(widgetConfig));

        string serialized = widgetConfig.GetRawText();
        if (Encoding.UTF8.GetByteCount(serialized) > 16_384)
            throw new ArgumentException("Cấu hình widget không được vượt quá 16 KB.", nameof(widgetConfig));

        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE shops
            SET widget_config = $2::jsonb,
                updated_at = NOW()
            WHERE site_key = $1
            """, conn);
        cmd.Parameters.AddWithValue(normalized);
        cmd.Parameters.Add(new NpgsqlParameter { Value = serialized, NpgsqlDbType = NpgsqlDbType.Jsonb });

        int affected = await cmd.ExecuteNonQueryAsync(token);
        Invalidate(normalized);
        return affected > 0 ? await GetBySiteKeyAsync(normalized, token) : null;
    }

    public async Task<bool> DeleteShopAsync(string siteKey, CancellationToken token)
    {
        if (!TryNormalizeSiteKey(siteKey, out string normalized)) return false;
        string sourceKey = $"shop:{normalized}";

        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);

        await using (var delEntries = new NpgsqlCommand("DELETE FROM catalog_entries WHERE source_key = $1", conn, tx))
        {
            delEntries.Parameters.AddWithValue(sourceKey);
            await delEntries.ExecuteNonQueryAsync(token);
        }

        int removedShops;
        await using (var delShop = new NpgsqlCommand("DELETE FROM shops WHERE site_key = $1", conn, tx))
        {
            delShop.Parameters.AddWithValue(normalized);
            removedShops = await delShop.ExecuteNonQueryAsync(token);
        }

        await tx.CommitAsync(token);
        Invalidate(normalized);
        return removedShops > 0;
    }

    public async Task<CatalogItem[]> LoadCatalogAsync(string siteKey, CancellationToken token)
    {
        if (!TryNormalizeSiteKey(siteKey, out string normalized)) return [];
        string sourceKey = $"shop:{normalized}";

        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT identifier, record_kind, title, text_content, category,
                   price_amount, price_currency, availability, sku,
                   image_url, product_url, source_url, dimensions, attributes
            FROM catalog_entries
            WHERE source_key = $1
            ORDER BY item_index
            """, conn);
        cmd.Parameters.AddWithValue(sourceKey);

        var items = new List<CatalogItem>();
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            CatalogPrice? price = !reader.IsDBNull(5) && !reader.IsDBNull(6)
                ? new CatalogPrice(reader.GetDecimal(5), reader.GetString(6))
                : null;
            Dictionary<string, string>? attrs = null;
            if (!reader.IsDBNull(13))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(13), JsonSerializerOptions.Web);
                if (parsed is { Count: > 0 })
                    attrs = new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
            }

            items.Add(new CatalogItem
            {
                Id = reader.GetString(0),
                Kind = reader.GetString(1),
                Title = reader.GetString(2),
                Text = reader.IsDBNull(3) || string.IsNullOrEmpty(reader.GetString(3)) ? null : reader.GetString(3),
                Category = reader.IsDBNull(4) || string.IsNullOrEmpty(reader.GetString(4)) ? null : reader.GetString(4),
                Price = price,
                Availability = reader.IsDBNull(7) ? null : reader.GetString(7),
                Sku = reader.IsDBNull(8) ? null : reader.GetString(8),
                ImageUrl = reader.IsDBNull(9) ? null : reader.GetString(9),
                ProductUrl = reader.IsDBNull(10) ? null : reader.GetString(10),
                SourceUrl = reader.IsDBNull(11) ? null : reader.GetString(11),
                Dimensions = reader.IsDBNull(12) ? null : reader.GetString(12),
                Attributes = attrs
            });
        }
        return items.ToArray();
    }

    public async Task<ShopImportResult> ImportCatalogAsync(
        string siteKey, CatalogItem[] items, bool replaceAll, CancellationToken token)
    {
        if (!TryNormalizeSiteKey(siteKey, out string normalized))
            throw new ArgumentException("Mã shop (siteKey) không hợp lệ.", nameof(siteKey));

        var shop = await GetBySiteKeyAsync(normalized, token)
            ?? throw new KeyNotFoundException($"Không tìm thấy shop '{normalized}'.");

        string sourceKey = $"shop:{normalized}";
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);

        var existing = new Dictionary<string, (string? TextHash, string? ImageUrl)>(StringComparer.OrdinalIgnoreCase);
        await using (var readCmd = new NpgsqlCommand(
            "SELECT identifier, text_hash, image_url FROM catalog_entries WHERE source_key = $1", conn, tx))
        {
            readCmd.Parameters.AddWithValue(sourceKey);
            await using var reader = await readCmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                existing[reader.GetString(0)] = (
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2));
            }
        }

        int removed = 0;
        if (replaceAll)
        {
            string[] activeIds = items.Select(item => item.RecordId).ToArray();
            await using var pruneCmd = new NpgsqlCommand(
                "DELETE FROM catalog_entries WHERE source_key = $1 AND NOT (identifier = ANY($2))", conn, tx);
            pruneCmd.Parameters.AddWithValue(sourceKey);
            pruneCmd.Parameters.AddWithValue(activeIds);
            removed = await pruneCmd.ExecuteNonQueryAsync(token);
        }

        int imported = 0;
        int skippedUnchanged = 0;
        var collectedAttrKeys = new HashSet<string>(shop.AttributeKeys, StringComparer.OrdinalIgnoreCase);

        for (int index = 0; index < items.Length; index++)
        {
            CatalogItem item = items[index];
            if (item.Attributes is not null)
            {
                foreach (string key in item.Attributes.Keys)
                {
                    if (!string.IsNullOrWhiteSpace(key)) collectedAttrKeys.Add(key.Trim());
                }
            }

            string textHash = Sha256Hex(CatalogText.For(item));
            bool textUnchanged = existing.TryGetValue(item.RecordId, out var prev) && prev.TextHash == textHash;
            if (textUnchanged && string.Equals(prev.ImageUrl, item.ImageUrl, StringComparison.Ordinal))
                skippedUnchanged++;
            else
                imported++;

            await using var upsertCmd = new NpgsqlCommand(
                """
                INSERT INTO catalog_entries (
                    source_key, identifier, item_index, record_kind, title, text_content,
                    category, price_amount, price_currency, availability, sku, image_url,
                    product_url, source_url, dimensions, attributes, text_hash, updated_at
                ) VALUES (
                    $1, $2, $3, $4, $5, $6,
                    $7, $8, $9, $10, $11, $12,
                    $13, $14, $15, $16::jsonb, $17, NOW()
                )
                ON CONFLICT (source_key, identifier) DO UPDATE SET
                    item_index = EXCLUDED.item_index,
                    record_kind = EXCLUDED.record_kind,
                    title = EXCLUDED.title,
                    text_content = EXCLUDED.text_content,
                    category = EXCLUDED.category,
                    price_amount = EXCLUDED.price_amount,
                    price_currency = EXCLUDED.price_currency,
                    availability = EXCLUDED.availability,
                    sku = EXCLUDED.sku,
                    image_url = EXCLUDED.image_url,
                    product_url = EXCLUDED.product_url,
                    source_url = EXCLUDED.source_url,
                    dimensions = EXCLUDED.dimensions,
                    attributes = EXCLUDED.attributes,
                    text_embedding = CASE
                        WHEN catalog_entries.text_hash = EXCLUDED.text_hash THEN catalog_entries.text_embedding
                        ELSE NULL
                    END,
                    image_hash = CASE
                        WHEN catalog_entries.image_url IS NOT DISTINCT FROM EXCLUDED.image_url THEN catalog_entries.image_hash
                        ELSE NULL
                    END,
                    image_embedding = CASE
                        WHEN catalog_entries.image_url IS NOT DISTINCT FROM EXCLUDED.image_url THEN catalog_entries.image_embedding
                        ELSE NULL
                    END,
                    text_hash = EXCLUDED.text_hash,
                    updated_at = NOW()
                """, conn, tx);
            var money = item.Money;
            upsertCmd.Parameters.AddWithValue(sourceKey);
            upsertCmd.Parameters.AddWithValue(item.RecordId);
            upsertCmd.Parameters.AddWithValue(index);
            upsertCmd.Parameters.AddWithValue(item.RecordKind);
            upsertCmd.Parameters.AddWithValue(item.Title ?? "");
            upsertCmd.Parameters.AddWithValue(item.Text ?? "");
            upsertCmd.Parameters.AddWithValue(item.Category ?? "");
            upsertCmd.Parameters.AddWithValue(money is { } p ? p.Amount : DBNull.Value);
            upsertCmd.Parameters.AddWithValue(money is { } pc ? pc.Currency : DBNull.Value);
            upsertCmd.Parameters.AddWithValue((object?)item.Availability ?? DBNull.Value);
            upsertCmd.Parameters.AddWithValue((object?)item.Sku ?? DBNull.Value);
            upsertCmd.Parameters.AddWithValue((object?)item.ImageUrl ?? DBNull.Value);
            upsertCmd.Parameters.AddWithValue((object?)item.ProductUrl ?? DBNull.Value);
            upsertCmd.Parameters.AddWithValue((object?)item.SourceUrl ?? DBNull.Value);
            upsertCmd.Parameters.AddWithValue((object?)item.Dimensions ?? DBNull.Value);
            upsertCmd.Parameters.Add(new NpgsqlParameter
            {
                Value = JsonSerializer.Serialize(item.Attributes ?? [], JsonSerializerOptions.Web),
                NpgsqlDbType = NpgsqlDbType.Jsonb
            });
            upsertCmd.Parameters.AddWithValue(textHash);
            await upsertCmd.ExecuteNonQueryAsync(token);
        }

        string[] mergedAttrs = collectedAttrKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
        await using (var updateShopCmd = new NpgsqlCommand(
            "UPDATE shops SET attribute_keys = $2::jsonb, updated_at = NOW() WHERE site_key = $1", conn, tx))
        {
            updateShopCmd.Parameters.AddWithValue(normalized);
            updateShopCmd.Parameters.Add(new NpgsqlParameter
            {
                Value = JsonSerializer.Serialize(mergedAttrs, JsonSerializerOptions.Web),
                NpgsqlDbType = NpgsqlDbType.Jsonb
            });
            await updateShopCmd.ExecuteNonQueryAsync(token);
        }

        await tx.CommitAsync(token);
        Invalidate(normalized);
        return new ShopImportResult((await GetBySiteKeyAsync(normalized, token))!, imported, skippedUnchanged, removed);
    }

    public async Task<List<ShopDto>> SeedDemoShopsAsync(CancellationToken token)
    {
        await UpsertShopAsync(new UpsertShopRequest(
            SiteKey: "fashion-knott",
            Name: "The Knott Fashion",
            Industry: "Thời trang",
            DomainPrompt: "Chat tự nhiên, gần gũi như nhân viên tư vấn (xưng em, gọi khách theo tên hoặc anh/chị). Không kẻ bảng hay viết đoạn dày chữ; tách **giá**, chất liệu, màu, size I/II thành từng gạch đầu dòng ngắn có in đậm và xuống dòng sau mỗi giải thích, cuối tin nhắn hỏi nhẹ 1 câu để chốt size.",
            AttributeKeys: ["size", "color", "material"]), token);

        CatalogItem[] fashionItems = CatalogData.NormalizeAndValidate(
        [
            new CatalogItem
            {
                Id = "knott:hot-01",
                Kind = CatalogData.Product,
                Sku = "HOT-01",
                Title = "Áo khoác da lộn Cropped Suede",
                Text = "Áo khoác dáng ngắn chất liệu da lộn mềm, dễ phối cùng quần cạp cao.",
                Category = "Áo khoác",
                Price = new CatalogPrice(1_450_000, "VND"),
                Availability = "in_stock",
                Dimensions = "Size I, II",
                Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["size"] = "I, II",
                    ["color"] = "Nâu rêu",
                    ["material"] = "Da lộn"
                }
            },
            new CatalogItem
            {
                Id = "knott:jean-01",
                Kind = CatalogData.Product,
                Sku = "KNOTT-JEAN-01",
                Title = "Quần Jeans Back-Bite",
                Text = "Quần jeans ống đứng wash cổ điển, form tôn dáng.",
                Category = "Quần",
                Price = new CatalogPrice(950_000, "VND"),
                Availability = "in_stock",
                Dimensions = "Size I, II",
                Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["size"] = "I, II",
                    ["color"] = "Xanh denim",
                    ["material"] = "Denim 100% cotton"
                }
            },
            new CatalogItem
            {
                Id = "knott:shirt-01",
                Kind = CatalogData.Product,
                Sku = "KNOTT-SHIRT-01",
                Title = "Áo sơ mi Black Groom",
                Text = "Áo sơ mi đen form rộng nhẹ, ít nhăn, phù hợp đi làm và đi chơi.",
                Category = "Áo sơ mi",
                Price = new CatalogPrice(890_000, "VND"),
                Availability = "in_stock",
                Dimensions = "Size I, II",
                Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["size"] = "I, II",
                    ["color"] = "Đen",
                    ["material"] = "Cotton poplin"
                }
            },
            new CatalogItem
            {
                Id = "knott:policy-size",
                Kind = CatalogData.Knowledge,
                Title = "Chính sách đổi size trong 7 ngày",
                Text = "Khách hàng được đổi size miễn phí trong 7 ngày nếu sản phẩm còn nguyên tem mác.",
                Category = "Chính sách"
            }
        ], versioned: true).Records;
        await ImportCatalogAsync("fashion-knott", fashionItems, replaceAll: true, token);

        await UpsertShopAsync(new UpsertShopRequest(
            SiteKey: "tech-nova",
            Name: "Nova Mobile & Laptop",
            Industry: "Điện tử & Công nghệ",
            DomainPrompt: "Chat tự nhiên, thân thiện (xưng em, gọi khách theo tên hoặc anh/chị). Không kẻ bảng hay viết dồn 1 đoạn dài; tách **giá**, bảo hành và từng thông số chính (chip/RAM/camera/pin) thành từng gạch đầu dòng ngắn có in đậm và xuống dòng sau mỗi giải thích, cuối tin nhắn hỏi nhẹ nhu cầu hoặc màu khách thích.",
            AttributeKeys: ["chip", "ram", "storage", "color", "warranty", "duration"]), token);

        CatalogItem[] techItems = CatalogData.NormalizeAndValidate(
        [
            new CatalogItem
            {
                Id = "technova:hot-01",
                Kind = CatalogData.Product,
                Sku = "HOT-01",
                Title = "Xiaomi 18 Pro Max 512GB",
                Text = "Flagship màn 6.9 inch 120Hz, camera Leica 200MP, pin 7.050mAh, sạc nhanh 100W.",
                Category = "Điện thoại",
                Price = new CatalogPrice(38_990_000, "VND"),
                Availability = "in_stock",
                Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["chip"] = "Snapdragon 8 Elite Gen 6",
                    ["ram"] = "16GB",
                    ["storage"] = "512GB",
                    ["color"] = "Đỏ Đô",
                    ["warranty"] = "24 tháng"
                }
            },
            new CatalogItem
            {
                Id = "technova:mac-m4-16",
                Kind = CatalogData.Product,
                Sku = "MAC-M4-16",
                Title = "MacBook Air M4 13 inch 16GB/512GB",
                Text = "Laptop mỏng nhẹ chip Apple M4, thời lượng pin tới 18 giờ, phù hợp lập trình và văn phòng.",
                Category = "Laptop",
                Price = new CatalogPrice(27_990_000, "VND"),
                Availability = "in_stock",
                Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["chip"] = "Apple M4",
                    ["ram"] = "16GB",
                    ["storage"] = "512GB",
                    ["color"] = "Xanh Đêm",
                    ["warranty"] = "12 tháng"
                }
            },
            new CatalogItem
            {
                Id = "technova:care-clean",
                Kind = CatalogData.Service,
                Sku = "CARE-CLEAN-01",
                Title = "Gói dán cường lực & vệ sinh máy",
                Text = "Dán kính cường lực chống trầy và vệ sinh tản nhiệt tại quầy trong 20 phút.",
                Category = "Dịch vụ kỹ thuật",
                Price = new CatalogPrice(199_000, "VND"),
                Availability = "available",
                Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["duration"] = "20 phút"
                }
            },
            new CatalogItem
            {
                Id = "technova:policy-warranty",
                Kind = CatalogData.Knowledge,
                Title = "Chính sách bảo hành 1 đổi 1 trong 30 ngày",
                Text = "Áp dụng 1 đổi 1 trong 30 ngày đầu nếu phát sinh lỗi phần cứng từ nhà sản xuất.",
                Category = "Bảo hành"
            }
        ], versioned: true).Records;
        await ImportCatalogAsync("tech-nova", techItems, replaceAll: true, token);

        return await ListAsync(token);
    }

    private static ShopDto ReadShopRow(NpgsqlDataReader reader)
    {
        string[] attrs = [];
        if (!reader.IsDBNull(5))
            attrs = JsonSerializer.Deserialize<string[]>(reader.GetString(5), JsonSerializerOptions.Web) ?? [];
        string[] categories = reader.IsDBNull(11) ? [] : reader.GetFieldValue<string[]>(11);
        JsonElement? widgetConfig = null;
        if (reader.FieldCount > 12 && !reader.IsDBNull(12))
        {
            using var doc = JsonDocument.Parse(reader.GetString(12));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                widgetConfig = doc.RootElement.Clone();
        }
        string[] allowedOrigins = [];
        if (reader.FieldCount > 13 && !reader.IsDBNull(13))
            allowedOrigins = JsonSerializer.Deserialize<string[]>(reader.GetString(13), JsonSerializerOptions.Web) ?? [];

        return new ShopDto(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            attrs,
            reader.GetInt32(7),
            reader.GetInt32(8),
            reader.GetInt32(9),
            reader.GetInt32(10),
            categories,
            reader.GetFieldValue<DateTimeOffset>(6),
            widgetConfig,
            allowedOrigins);
    }

    private static string Sha256Hex(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{1,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex SiteKeyRegex();
}

public sealed record ShopDto(
    Guid Id,
    string SiteKey,
    string Name,
    string Industry,
    string DomainPrompt,
    string[] AttributeKeys,
    int ItemCount,
    int ProductCount,
    int ServiceCount,
    int KnowledgeCount,
    string[] Categories,
    DateTimeOffset UpdatedAt,
    JsonElement? WidgetConfig = null,
    string[]? AllowedOrigins = null);

public sealed record UpsertShopRequest(
    string SiteKey,
    string Name,
    string Industry,
    string? DomainPrompt = null,
    string[]? AttributeKeys = null,
    string[]? AllowedOrigins = null);

public sealed record ShopImportResult(
    ShopDto Shop,
    int Imported,
    int SkippedUnchanged,
    int Removed);
