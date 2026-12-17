using Microsoft.Extensions.Logging;
using Npgsql;

namespace AIChat;

public static class PostgresSchema
{
    public static string BuildDdl(int embeddingDimensions = ArkEmbeddingClient.Dimensions) => """
        CREATE EXTENSION IF NOT EXISTS vector;
        CREATE EXTENSION IF NOT EXISTS pg_trgm;
        CREATE EXTENSION IF NOT EXISTS unaccent;

        CREATE OR REPLACE FUNCTION immutable_unaccent(text)
        RETURNS text
        LANGUAGE sql
        IMMUTABLE PARALLEL SAFE STRICT
        AS $$ SELECT public.unaccent('public.unaccent', $1) $$;

        CREATE TABLE IF NOT EXISTS conversations (
            id UUID PRIMARY KEY,
            title VARCHAR(160) NOT NULL,
            pinned BOOLEAN NOT NULL DEFAULT FALSE,
            context TEXT NOT NULL DEFAULT '',
            settings JSONB NOT NULL DEFAULT '{}'::jsonb,
            site_key VARCHAR(64) NULL,
            memory_summary TEXT NULL,
            memory_covered INT NOT NULL DEFAULT 0,
            updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );

        CREATE INDEX IF NOT EXISTS idx_conversations_listing
            ON conversations (pinned DESC, updated_at DESC);
        CREATE INDEX IF NOT EXISTS idx_conversations_title_trgm
            ON conversations USING gin (immutable_unaccent(lower(title)) gin_trgm_ops);
        CREATE INDEX IF NOT EXISTS idx_conversations_settings_gin
            ON conversations USING gin (settings jsonb_path_ops);
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS site_key VARCHAR(64) NULL;
        UPDATE conversations SET site_key = NULLIF(lower(btrim(settings->>'siteKey')), '') WHERE site_key IS NULL AND settings ? 'siteKey';
        CREATE INDEX IF NOT EXISTS idx_conversations_site_updated ON conversations (site_key, updated_at DESC);

        CREATE TABLE IF NOT EXISTS conversation_messages (
            id BIGSERIAL PRIMARY KEY,
            conversation_id UUID NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
            seq INT NOT NULL,
            role VARCHAR(16) NOT NULL,
            text_content TEXT NOT NULL DEFAULT '',
            reasoning_content TEXT NULL,
            thumbnail TEXT NULL,
            image_only BOOLEAN NOT NULL DEFAULT FALSE,
            products JSONB NULL,
            sources JSONB NULL,
            images JSONB NULL,
            elapsed_ms INT NULL,
            sent_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            UNIQUE (conversation_id, seq)
        );
        ALTER TABLE conversation_messages ADD COLUMN IF NOT EXISTS reasoning_content TEXT NULL;

        CREATE INDEX IF NOT EXISTS idx_messages_conv_seq
            ON conversation_messages (conversation_id, seq);
        CREATE INDEX IF NOT EXISTS idx_messages_text_trgm
            ON conversation_messages USING gin (immutable_unaccent(lower(text_content)) gin_trgm_ops);

        CREATE TABLE IF NOT EXISTS quotes (
            id UUID PRIMARY KEY,
            created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            name VARCHAR(80) NOT NULL,
            contact VARCHAR(120) NOT NULL,
            budget_vnd INT NULL,
            notes TEXT NOT NULL DEFAULT '',
            products JSONB NOT NULL,
            image_data TEXT NULL,
            site_key VARCHAR(64) NULL,
            status VARCHAR(32) NOT NULL DEFAULT 'new'
        );

        ALTER TABLE quotes ADD COLUMN IF NOT EXISTS site_key VARCHAR(64) NULL;
        ALTER TABLE quotes ADD COLUMN IF NOT EXISTS status VARCHAR(32) NOT NULL DEFAULT 'new';

        CREATE INDEX IF NOT EXISTS idx_quotes_created
            ON quotes (created_at DESC);
        CREATE INDEX IF NOT EXISTS idx_quotes_site_created ON quotes (site_key, created_at DESC);

        CREATE TABLE IF NOT EXISTS shops (
            id UUID PRIMARY KEY,
            site_key VARCHAR(64) NOT NULL UNIQUE,
            name VARCHAR(120) NOT NULL,
            industry VARCHAR(64) NOT NULL DEFAULT 'general',
            domain_prompt TEXT NOT NULL DEFAULT '',
            attribute_keys JSONB NOT NULL DEFAULT '[]'::jsonb,
            widget_config JSONB NOT NULL DEFAULT '{}'::jsonb,
            allowed_origins JSONB NOT NULL DEFAULT '[]'::jsonb,
            created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );

        ALTER TABLE shops ADD COLUMN IF NOT EXISTS widget_config JSONB NOT NULL DEFAULT '{}'::jsonb;
        ALTER TABLE shops ADD COLUMN IF NOT EXISTS allowed_origins JSONB NOT NULL DEFAULT '[]'::jsonb;

        CREATE INDEX IF NOT EXISTS idx_shops_updated
            ON shops (updated_at DESC);

        CREATE TABLE IF NOT EXISTS admin_users (
            id UUID PRIMARY KEY,
            username VARCHAR(64) NOT NULL UNIQUE,
            display_name VARCHAR(120) NOT NULL DEFAULT '',
            password_hash TEXT NOT NULL,
            role VARCHAR(32) NOT NULL DEFAULT 'super_admin',
            site_keys JSONB NOT NULL DEFAULT '[]'::jsonb,
            is_active BOOLEAN NOT NULL DEFAULT TRUE,
            token_version INT NOT NULL DEFAULT 1,
            created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            last_login_at TIMESTAMPTZ NULL
        );

        CREATE INDEX IF NOT EXISTS idx_admin_users_updated
            ON admin_users (updated_at DESC);

        CREATE TABLE IF NOT EXISTS catalog_entries (
            source_key TEXT NOT NULL,
            identifier TEXT NOT NULL,
            item_index INT NOT NULL,
            record_kind VARCHAR(32) NOT NULL,
            title TEXT NOT NULL,
            text_content TEXT NOT NULL DEFAULT '',
            category TEXT NOT NULL DEFAULT '',
            price_amount NUMERIC NULL,
            price_currency VARCHAR(8) NULL,
            availability VARCHAR(32) NULL,
            sku VARCHAR(64) NULL,
            image_url TEXT NULL,
            product_url TEXT NULL,
            source_url TEXT NULL,
            dimensions TEXT NULL,
            attributes JSONB NOT NULL DEFAULT '{}'::jsonb,
            text_hash TEXT NULL,
            image_hash TEXT NULL,
            text_embedding halfvec(__EMBEDDING_DIMENSIONS__) NULL,
            image_embedding halfvec(__EMBEDDING_DIMENSIONS__) NULL,
            updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            PRIMARY KEY (source_key, identifier)
        );

        ALTER TABLE catalog_entries ADD COLUMN IF NOT EXISTS source_url TEXT NULL;

        CREATE INDEX IF NOT EXISTS idx_catalog_kind_cat_price
            ON catalog_entries (source_key, record_kind, category, price_amount);
        CREATE INDEX IF NOT EXISTS idx_catalog_attrs_gin
            ON catalog_entries USING gin (attributes jsonb_path_ops);
        CREATE INDEX IF NOT EXISTS idx_catalog_search_trgm
            ON catalog_entries USING gin (immutable_unaccent(lower(title || ' ' || category || ' ' || text_content)) gin_trgm_ops);
        CREATE INDEX IF NOT EXISTS idx_catalog_text_hnsw
            ON catalog_entries USING hnsw (text_embedding halfvec_cosine_ops)
            WHERE text_embedding IS NOT NULL;
        CREATE INDEX IF NOT EXISTS idx_catalog_image_hnsw
            ON catalog_entries USING hnsw (image_embedding halfvec_cosine_ops)
            WHERE image_embedding IS NOT NULL;
        """.Replace("__EMBEDDING_DIMENSIONS__", embeddingDimensions.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

public sealed class PostgresDatabase : IDisposable
{
    private readonly string connectionString;
    private readonly ILogger<PostgresDatabase> logger;
    private readonly SemaphoreSlim initLock = new(1);
    private NpgsqlDataSource? dataSource;

    public PostgresDatabase(string connectionString, ILogger<PostgresDatabase> logger)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("PostgreSQL connection string is required.", nameof(connectionString));
        this.connectionString = connectionString.Trim();
        this.logger = logger;
    }

    public bool SchemaReady { get; private set; }
    public string? LastError { get; private set; }

    public static string? ConfiguredConnectionString()
    {
        string? raw = AppSettings.Get("Postgres:ConnectionString", "AICHAT_POSTGRES_CONNECTION_STRING", "ConnectionStrings:Postgres");
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    public static PostgresDatabase? TryCreate(ILoggerFactory loggerFactory) =>
        ConfiguredConnectionString() is { } cs ? new PostgresDatabase(cs, loggerFactory.CreateLogger<PostgresDatabase>()) : null;

    public async Task<NpgsqlDataSource> GetDataSourceAsync(CancellationToken token)
    {
        if (dataSource is { } ready && SchemaReady) return ready;

        await initLock.WaitAsync(token);
        try
        {
            if (dataSource is { } initialized && SchemaReady) return initialized;

            var bootstrapBuilder = new NpgsqlDataSourceBuilder(connectionString);
            await using (var bootstrapSource = bootstrapBuilder.Build())
            await using (var conn = await bootstrapSource.OpenConnectionAsync(token))
            await using (var cmd = new NpgsqlCommand(PostgresSchema.BuildDdl(), conn))
            {
                await cmd.ExecuteNonQueryAsync(token);
            }

            // Build the pooled data source after CREATE EXTENSION vector so pgvector types resolve cleanly.
            dataSource?.Dispose();
            var builder = new NpgsqlDataSourceBuilder(connectionString);
            builder.UseVector();
            dataSource = builder.Build();
            SchemaReady = true;
            LastError = null;
            logger.LogInformation("PostgreSQL schema and pgvector/pg_trgm indexes ready.");
            return dataSource;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            LastError = ex.Message;
            throw;
        }
        finally
        {
            initLock.Release();
        }
    }

    public async Task<bool> TryInitializeAsync(CancellationToken token)
    {
        try
        {
            await GetDataSourceAsync(token);
            return true;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("PostgreSQL initialization failed ({Type}): {Message}", ex.GetType().Name, ex.Message);
            return false;
        }
    }

    public void Dispose()
    {
        dataSource?.Dispose();
        initLock.Dispose();
    }
}
