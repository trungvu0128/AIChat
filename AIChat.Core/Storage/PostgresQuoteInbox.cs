using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace AIChat;

public sealed class PostgresQuoteInbox(PostgresDatabase database) : IQuoteInbox
{
    public async Task<SavedQuote> SaveAsync(SavedQuote quote, CancellationToken token)
    {
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO quotes (id, created_at, name, contact, budget_vnd, notes, products, image_data)
            VALUES ($1, $2, $3, $4, $5, $6, $7::jsonb, $8)
            ON CONFLICT (id) DO NOTHING
            """, conn);
        cmd.Parameters.AddWithValue(quote.Id);
        cmd.Parameters.AddWithValue(quote.CreatedAt.UtcDateTime);
        cmd.Parameters.AddWithValue(quote.Name);
        cmd.Parameters.AddWithValue(quote.Contact);
        cmd.Parameters.AddWithValue((object?)quote.BudgetVnd ?? DBNull.Value);
        cmd.Parameters.AddWithValue(quote.Notes);
        cmd.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(quote.Products, JsonSerializerOptions.Web), NpgsqlDbType = NpgsqlDbType.Jsonb });
        cmd.Parameters.AddWithValue((object?)quote.ImageData ?? DBNull.Value);

        int rows = await cmd.ExecuteNonQueryAsync(token);
        if (rows == 0 && await ReadAsync(quote.Id, token) is { } existing)
            return existing;
        return quote;
    }

    public async Task<SavedQuote?> ReadAsync(Guid id, CancellationToken token)
    {
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);

        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, created_at, name, contact, budget_vnd, notes, products, image_data
            FROM quotes
            WHERE id = $1
            """, conn);
        cmd.Parameters.AddWithValue(id);

        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;

        var products = JsonSerializer.Deserialize<CatalogProduct[]>(reader.GetString(6), JsonSerializerOptions.Web) ?? [];
        return new SavedQuote(
            reader.GetGuid(0),
            reader.GetFieldValue<DateTimeOffset>(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetInt32(4),
            reader.GetString(5),
            products,
            reader.IsDBNull(7) ? null : reader.GetString(7));
    }

    public async Task<List<QuotePreview>> ListAsync(CancellationToken token)
    {
        var dataSource = await database.GetDataSourceAsync(token);
        await using var conn = await dataSource.OpenConnectionAsync(token);

        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, created_at, name, budget_vnd, products
            FROM quotes
            ORDER BY created_at DESC
            LIMIT 50
            """, conn);

        var quotes = new List<QuotePreview>();
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var products = JsonSerializer.Deserialize<CatalogProduct[]>(reader.GetString(4), JsonSerializerOptions.Web) ?? [];
            quotes.Add(new QuotePreview(
                reader.GetGuid(0),
                reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                products.Select(item => item.Title).ToArray()));
        }
        return quotes;
    }
}
