using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;

namespace AIChat;

public sealed class PostgresConversationStore(PostgresDatabase database)
{
    public async Task<List<ConversationDto>> ListAsync(string? query, CancellationToken token, string[]? allowedSiteKeys = null)
    {
        if (allowedSiteKeys is { Length: 0 }) return [];
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);

        string? search = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var conversations = new List<ConversationDto>();

        string sql = search is null
            ? """
              SELECT c.id, c.title, c.pinned, c.context, c.settings, c.memory_summary, c.memory_covered, c.updated_at
              FROM conversations c
              ORDER BY c.pinned DESC, c.updated_at DESC
              LIMIT 200
              """
            : """
              SELECT id, title, pinned, context, settings, memory_summary, memory_covered, updated_at
              FROM conversations c
              WHERE (immutable_unaccent(lower(c.title)) LIKE '%' || immutable_unaccent(lower($1)) || '%'
                 OR EXISTS (
                     SELECT 1
                     FROM conversation_messages m
                     WHERE m.conversation_id = c.id
                       AND immutable_unaccent(lower(m.text_content)) LIKE '%' || immutable_unaccent(lower($1)) || '%'
                 ))
              ORDER BY c.pinned DESC,
                       similarity(immutable_unaccent(lower(c.title)), immutable_unaccent(lower($1))) DESC,
                       c.updated_at DESC
              LIMIT 200
              """;

        if (allowedSiteKeys is { Length: > 0 })
        {
            int tenantParameter = search is null ? 1 : 2;
            string where = $"(lower(btrim(c.site_key)) = ANY(${tenantParameter}) OR lower(btrim(c.settings->>'siteKey')) = ANY(${tenantParameter}))";
            if (search is null)
                sql = sql.Replace("FROM conversations c", $"FROM conversations c WHERE {where}", StringComparison.Ordinal);
            else
                sql = sql.Replace("WHERE (immutable_unaccent", $"WHERE {where} AND (immutable_unaccent", StringComparison.Ordinal);
        }

        await using (var cmd = new NpgsqlCommand(sql, conn))
        {
            if (search is not null) cmd.Parameters.AddWithValue(search);
            if (allowedSiteKeys is { Length: > 0 }) cmd.Parameters.AddWithValue(allowedSiteKeys);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                conversations.Add(ReadConversationHeader(reader));
            }
        }

        if (conversations.Count == 0) return conversations;

        var byId = conversations.ToDictionary(item => item.Id);
        var messageLists = byId.Keys.ToDictionary(id => id, _ => new List<ConversationMessageDto>());

        await using (var msgCmd = new NpgsqlCommand(
            """
            SELECT conversation_id, role, text_content, reasoning_content, thumbnail, image_only, products, sources, images, elapsed_ms, sent_at
            FROM conversation_messages
            WHERE conversation_id = ANY($1)
            ORDER BY conversation_id, seq
            """, conn))
        {
            msgCmd.Parameters.AddWithValue(byId.Keys.ToArray());
            await using var reader = await msgCmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                Guid convId = reader.GetGuid(0);
                if (messageLists.TryGetValue(convId, out var list))
                {
                    list.Add(ReadMessage(reader));
                }
            }
        }

        for (int i = 0; i < conversations.Count; i++)
        {
            var conv = conversations[i];
            conversations[i] = conv with { Messages = messageLists[conv.Id].ToArray() };
        }
        return conversations;
    }

    public async Task<ConversationDto?> GetAsync(Guid id, CancellationToken token)
    {
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);

        ConversationDto? header = null;
        await using (var cmd = new NpgsqlCommand(
            """
            SELECT id, title, pinned, context, settings, memory_summary, memory_covered, updated_at
            FROM conversations
            WHERE id = $1
            """, conn))
        {
            cmd.Parameters.AddWithValue(id);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            header = ReadConversationHeader(reader);
        }

        var messages = new List<ConversationMessageDto>();
        await using (var msgCmd = new NpgsqlCommand(
            """
            SELECT conversation_id, role, text_content, reasoning_content, thumbnail, image_only, products, sources, images, elapsed_ms, sent_at
            FROM conversation_messages
            WHERE conversation_id = $1
            ORDER BY seq
            """, conn))
        {
            msgCmd.Parameters.AddWithValue(id);
            await using var reader = await msgCmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                messages.Add(ReadMessage(reader));
            }
        }

        return header with { Messages = messages.ToArray() };
    }

    public async Task<ConversationDto> UpsertAsync(ConversationDto chat, CancellationToken token)
    {
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);

        var normalized = NormalizeConversation(chat);
        await UpsertSingleInTxAsync(conn, tx, normalized, token);
        await tx.CommitAsync(token);
        return normalized;
    }

    public async Task<int> ImportMissingAsync(IEnumerable<ConversationDto> chats, CancellationToken token)
    {
        var list = chats.Select(NormalizeConversation).ToArray();
        if (list.Length == 0) return 0;

        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);

        var existingIds = new HashSet<Guid>();
        await using (var existingCmd = new NpgsqlCommand("SELECT id FROM conversations WHERE id = ANY($1)", conn, tx))
        {
            existingCmd.Parameters.AddWithValue(list.Select(c => c.Id).ToArray());
            await using var reader = await existingCmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                existingIds.Add(reader.GetGuid(0));
        }

        int inserted = 0;
        foreach (var chat in list)
        {
            if (existingIds.Contains(chat.Id)) continue;
            await UpsertSingleInTxAsync(conn, tx, chat, token);
            inserted++;
        }

        await tx.CommitAsync(token);
        return inserted;
    }

    public async Task<bool> PatchAsync(Guid id, ConversationPatchDto patch, CancellationToken token)
    {
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);

        var sets = new List<string>();
        var cmd = new NpgsqlCommand { Connection = conn };
        int paramIndex = 1;

        void AddParam(string column, object value, NpgsqlDbType? dbType = null)
        {
            string placeholder = $"${paramIndex++}";
            sets.Add(dbType == NpgsqlDbType.Jsonb ? $"{column} = {placeholder}::jsonb" : $"{column} = {placeholder}");
            cmd.Parameters.Add(dbType is { } t ? new NpgsqlParameter { Value = value, NpgsqlDbType = t } : new NpgsqlParameter { Value = value });
        }

        if (patch.Name is { } name)
        {
            string clean = name.Trim();
            if (clean.Length > 160) clean = clean[..160];
            if (clean.Length > 0) AddParam("title", clean);
        }
        if (patch.Pinned is { } pinned) AddParam("pinned", pinned);
        if (patch.Context is { } context) AddParam("context", context.Length > 4000 ? context[..4000] : context);
        if (patch.Settings is { } settings)
        {
            AddParam("settings", settings.GetRawText(), NpgsqlDbType.Jsonb);
            AddParam("site_key", SiteKeyFromSettings(settings) ?? (object)DBNull.Value);
        }
        if (patch.ClearMemory == true)
        {
            sets.Add("memory_summary = NULL");
            sets.Add("memory_covered = 0");
        }
        else if (patch.Memory is { } memory)
        {
            AddParam("memory_summary", (object?)memory.Summary ?? DBNull.Value);
            AddParam("memory_covered", Math.Max(0, memory.Covered));
        }

        if (sets.Count == 0) return true;

        string idPlaceholder = $"${paramIndex}";
        cmd.Parameters.AddWithValue(id);
        cmd.CommandText = $"UPDATE conversations SET {string.Join(", ", sets)} WHERE id = {idPlaceholder}";

        await using (cmd)
        {
            return await cmd.ExecuteNonQueryAsync(token) > 0;
        }
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken token)
    {
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);
        await using var cmd = new NpgsqlCommand("DELETE FROM conversations WHERE id = $1", conn);
        cmd.Parameters.AddWithValue(id);
        return await cmd.ExecuteNonQueryAsync(token) > 0;
    }

    private static async Task UpsertSingleInTxAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, ConversationDto chat, CancellationToken token)
    {
        await using (var cmd = new NpgsqlCommand(
            """
            INSERT INTO conversations (id, title, pinned, context, settings, site_key, memory_summary, memory_covered, updated_at)
            VALUES ($1, $2, $3, $4, $5::jsonb, $6, $7, $8, $9)
            ON CONFLICT (id) DO UPDATE SET
                title = EXCLUDED.title,
                pinned = EXCLUDED.pinned,
                context = EXCLUDED.context,
                settings = EXCLUDED.settings,
                site_key = EXCLUDED.site_key,
                memory_summary = EXCLUDED.memory_summary,
                memory_covered = EXCLUDED.memory_covered,
                updated_at = EXCLUDED.updated_at
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue(chat.Id);
            cmd.Parameters.AddWithValue(chat.Name);
            cmd.Parameters.AddWithValue(chat.Pinned);
            cmd.Parameters.AddWithValue(chat.Context);
            cmd.Parameters.Add(new NpgsqlParameter
            {
                Value = chat.Settings is { } s ? s.GetRawText() : "{}",
                NpgsqlDbType = NpgsqlDbType.Jsonb
            });
            cmd.Parameters.AddWithValue((object?)ConversationSiteKey(chat) ?? DBNull.Value);
            cmd.Parameters.AddWithValue((object?)chat.Memory?.Summary ?? DBNull.Value);
            cmd.Parameters.AddWithValue(chat.Memory?.Covered ?? 0);
            cmd.Parameters.AddWithValue(chat.UpdatedAt.UtcDateTime);
            await cmd.ExecuteNonQueryAsync(token);
        }

        await using (var delCmd = new NpgsqlCommand(
            "DELETE FROM conversation_messages WHERE conversation_id = $1", conn, tx))
        {
            delCmd.Parameters.AddWithValue(chat.Id);
            await delCmd.ExecuteNonQueryAsync(token);
        }

        var messages = chat.Messages ?? [];
        for (int seq = 0; seq < messages.Length; seq++)
        {
            var msg = messages[seq];
            await using var msgCmd = new NpgsqlCommand(
                """
                INSERT INTO conversation_messages (
                    conversation_id, seq, role, text_content, reasoning_content, thumbnail, image_only,
                    products, sources, images, elapsed_ms, sent_at
                ) VALUES (
                    $1, $2, $3, $4, $5, $6, $7,
                    $8::jsonb, $9::jsonb, $10::jsonb, $11, $12
                )
                """, conn, tx);
            msgCmd.Parameters.AddWithValue(chat.Id);
            msgCmd.Parameters.AddWithValue(seq);
            msgCmd.Parameters.AddWithValue(msg.Role == "user" ? "user" : "assistant");
            msgCmd.Parameters.AddWithValue(msg.Text ?? "");
            msgCmd.Parameters.AddWithValue((object?)msg.Reasoning ?? DBNull.Value);
            msgCmd.Parameters.AddWithValue((object?)msg.Thumbnail ?? DBNull.Value);
            msgCmd.Parameters.AddWithValue(msg.ImageOnly == true);
            msgCmd.Parameters.Add(new NpgsqlParameter
            {
                Value = msg.Products is { } p ? (object)p.GetRawText() : DBNull.Value,
                NpgsqlDbType = NpgsqlDbType.Jsonb
            });
            msgCmd.Parameters.Add(new NpgsqlParameter
            {
                Value = msg.Sources is { } src ? (object)src.GetRawText() : DBNull.Value,
                NpgsqlDbType = NpgsqlDbType.Jsonb
            });
            msgCmd.Parameters.Add(new NpgsqlParameter
            {
                Value = msg.Images is { } img ? (object)img.GetRawText() : DBNull.Value,
                NpgsqlDbType = NpgsqlDbType.Jsonb
            });
            msgCmd.Parameters.AddWithValue((object?)msg.ElapsedMs ?? DBNull.Value);
            msgCmd.Parameters.AddWithValue((msg.SentAt ?? chat.UpdatedAt).UtcDateTime);
            await msgCmd.ExecuteNonQueryAsync(token);
        }
    }

    internal static string? ConversationSiteKey(ConversationDto chat)
    {
        return chat.Settings is { } settings ? SiteKeyFromSettings(settings) : null;
    }

    internal static string? SiteKeyFromSettings(JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object
            || !settings.TryGetProperty("siteKey", out var siteKey)
            || siteKey.ValueKind != JsonValueKind.String
            || !PostgresShopStore.TryNormalizeSiteKey(siteKey.GetString(), out string normalized)) return null;
        return normalized;
    }

    private static ConversationDto NormalizeConversation(ConversationDto chat)
    {
        string name = string.IsNullOrWhiteSpace(chat.Name) ? "Chat chưa đặt tên" : chat.Name.Trim();
        if (name.Length > 160) name = name[..160];
        string context = chat.Context ?? "";
        if (context.Length > 4000) context = context[..4000];
        return chat with
        {
            Id = chat.Id == Guid.Empty ? Guid.NewGuid() : chat.Id,
            Name = name,
            Context = context,
            UpdatedAt = chat.UpdatedAt == default ? DateTimeOffset.UtcNow : chat.UpdatedAt,
            Messages = chat.Messages ?? []
        };
    }

    private static ConversationDto ReadConversationHeader(NpgsqlDataReader reader)
    {
        using var settingsDoc = JsonDocument.Parse(reader.GetString(4));
        string? summary = reader.IsDBNull(5) ? null : reader.GetString(5);
        int covered = reader.GetInt32(6);
        return new ConversationDto(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetBoolean(2),
            reader.GetString(3),
            settingsDoc.RootElement.Clone(),
            string.IsNullOrWhiteSpace(summary) ? null : new ConversationMemoryDto(summary, covered),
            reader.GetFieldValue<DateTimeOffset>(7),
            []);
    }

    private static ConversationMessageDto ReadMessage(NpgsqlDataReader reader)
    {
        static JsonElement? ParseJson(NpgsqlDataReader r, int ordinal)
        {
            if (r.IsDBNull(ordinal)) return null;
            using var doc = JsonDocument.Parse(r.GetString(ordinal));
            return doc.RootElement.Clone();
        }

        return new ConversationMessageDto(
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetBoolean(5) ? true : null,
            ParseJson(reader, 6),
            ParseJson(reader, 7),
            ParseJson(reader, 8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9),
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.IsDBNull(3) ? null : reader.GetString(3));
    }
}

public sealed record ConversationDto(
    Guid Id,
    string Name,
    bool Pinned,
    string Context,
    JsonElement? Settings,
    ConversationMemoryDto? Memory,
    DateTimeOffset UpdatedAt,
    ConversationMessageDto[]? Messages);

public sealed record ConversationMemoryDto(string? Summary, int Covered);

public sealed record ConversationMessageDto(
    string Role,
    string Text,
    string? Thumbnail = null,
    bool? ImageOnly = null,
    JsonElement? Products = null,
    JsonElement? Sources = null,
    JsonElement? Images = null,
    int? ElapsedMs = null,
    DateTimeOffset? SentAt = null,
    string? Reasoning = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Thumbnail { get; init; } = Thumbnail;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reasoning { get; init; } = Reasoning;
}

public sealed record ConversationPatchDto(
    string? Name = null,
    bool? Pinned = null,
    string? Context = null,
    JsonElement? Settings = null,
    ConversationMemoryDto? Memory = null,
    bool? ClearMemory = null);
