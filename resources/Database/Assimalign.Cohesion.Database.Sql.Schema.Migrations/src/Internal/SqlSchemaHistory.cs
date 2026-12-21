using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>Reads applied document revisions and reconciles them with the script journal.</summary>
internal readonly record struct SqlSchemaHistory(long Revision, SqlCompiledSchema? Current,
    SqlCompiledSchema? Previous, SqlSchemaTransition? Pending)
{
    internal const string Table = "__cohesion_schema";
    internal const int MaximumBytes = 1024 * 1024;
    internal const int ChunkBytes = 3072;
    private const int maximumParts = (MaximumBytes + ChunkBytes - 1) / ChunkBytes;
    private static readonly UTF8Encoding _utf8 = new(false, true);

    internal static async ValueTask<SqlSchemaHistory> ReadAsync(SqlDatabaseSession session,
        IReadOnlyList<SqlScriptReceipt> receipts, bool exists, CancellationToken token)
    {
        var chain = new Dictionary<long, SqlSchemaTransition>();
        SqlSchemaTransition? pending = null;
        foreach (var receipt in receipts)
        {
            token.ThrowIfCancellationRequested();
            if (!receipt.Name.StartsWith(SqlSchemaTransition.Prefix, StringComparison.Ordinal)) { continue; }
            var step = SqlSchemaTransition.Parse(receipt.Name);
            if (!chain.TryAdd(step.Revision, step) || !receipt.IsComplete && pending is not null)
            { throw SqlSchemaTransition.Invalid(receipt.Name); }
            if (!receipt.IsComplete) { pending = step; }
        }

        string? prior = null;
        for (long source = 0; source < chain.Count; source++)
        {
            if (!chain.TryGetValue(source, out var step) || step.Source != prior ||
                pending?.Revision == source && source != chain.Count - 1)
            { throw Invalid(source + 1); }
            prior = step.Target;
        }

        if (!exists)
        {
            // The engine can reserve the very first receipt before CREATE TABLE commits.
            if (chain.Count != 0 && pending?.Revision != 0) { throw Invalid(1); }
            return new(0, null, null, pending);
        }
        if (chain.Count == 0) { throw Invalid(1); }

        // Check the entire chain of identities and part numbers without loading old payloads.
        long revision = 0;
        int next = 0, parts = 0;
        const string headers = "SELECT revision, part, parts, digest FROM dbo.__cohesion_schema ORDER BY revision, part";
        await using (var rows = (DatabaseResultSet)await session.ExecuteAsync(headers, cancellationToken: token).ConfigureAwait(false))
        {
            await foreach (var row in rows.GetRowsAsync(token).ConfigureAwait(false))
            {
                if (row.GetValue(0) is not long number || row.GetValue(1) is not int part ||
                    row.GetValue(2) is not int count || row.GetValue(3) is not string digest ||
                    count is < 1 or > maximumParts || number < 1 ||
                    !chain.TryGetValue(number - 1, out var identity) || digest != identity.Target)
                { throw Invalid(revision + 1); }
                if (number != revision)
                {
                    if (number != revision + 1 || next != parts) { throw Invalid(number); }
                    revision = number;
                    parts = count;
                    next = 0;
                }
                if (parts != count || part != next++ || part >= parts) { throw Invalid(number); }
            }
        }
        if (next != parts || revision != chain.Count && revision != pending?.Revision)
        { throw Invalid(revision); }

        var current = revision == 0 ? null : await ReadDocumentAsync(session, revision, chain[revision - 1].Target, token).ConfigureAwait(false);
        // The final INSERT can be durable while the receipt still lacks its last statement.
        var previous = revision > 1 && pending?.Revision == revision - 1
            ? await ReadDocumentAsync(session, revision - 1, chain[revision - 2].Target, token).ConfigureAwait(false)
            : null;
        return new(revision, current, previous, pending);
    }

    private static async ValueTask<SqlCompiledSchema> ReadDocumentAsync(SqlDatabaseSession session, long revision,
        string digest, CancellationToken token)
    {
        string query = FormattableString.Invariant(
            $"SELECT part, parts, payload FROM dbo.__cohesion_schema WHERE revision = {revision} ORDER BY part");
        await using var rows = (DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: token).ConfigureAwait(false);
        byte[]? bytes = null;
        int length = 0, next = 0, parts = 0;
        await foreach (var row in rows.GetRowsAsync(token).ConfigureAwait(false))
        {
            if (row.GetValue(0) is not int part || row.GetValue(1) is not int count ||
                row.GetValue(2) is not string payload || part != next++ || count is < 1 or > maximumParts ||
                part >= count || payload.Length is < 4 or > 4096)
            { throw Invalid(revision); }
            if (bytes is null)
            {
                parts = count;
                bytes = new byte[Math.Min(count * ChunkBytes, MaximumBytes)];
            }
            if (count != parts || !Convert.TryFromBase64String(payload, bytes.AsSpan(length), out int written) ||
                written == 0 || part < parts - 1 && written != ChunkBytes ||
                Convert.ToBase64String(bytes, length, written) != payload)
            { throw Invalid(revision); }
            length += written;
        }
        if (bytes is null || next != parts) { throw Invalid(revision); }
        try
        {
            string document = _utf8.GetString(bytes, 0, length);
            var schema = SqlCompiledSchemaSerializer.Deserialize(document);
            if (schema.CanonicalDocument != document || schema.Hash != digest ||
                !string.Equals(schema.Name, session.Database.Name, StringComparison.OrdinalIgnoreCase))
            { throw Invalid(revision); }
            return schema;
        }
        catch (Exception error) when (error is DecoderFallbackException or SqlSchemaValidationException)
        {
            var invalid = Invalid(revision);
            throw new SqlSchemaMigrationException(invalid.Message, invalid.Diagnostics, error);
        }
    }

    internal static SqlSchemaMigrationException Invalid(long revision)
        => SqlSchemaTransition.Failure("CS03201", ErrorMessages.SchemaHistoryInvalid, revision);

    internal static int CheckSize(SqlCompiledSchema schema)
    {
        int size = _utf8.GetByteCount(schema.CanonicalDocument);
        if (size > MaximumBytes)
        { throw SqlSchemaTransition.Failure("CS03101", ErrorMessages.SchemaRecordTooLarge, schema.Name, size, MaximumBytes); }
        return size;
    }

    internal static string Insert(SqlCompiledSchema schema)
    {
        int size = CheckSize(schema);
        byte[] bytes = _utf8.GetBytes(schema.CanonicalDocument);
        int parts = (size + ChunkBytes - 1) / ChunkBytes;
        var sql = new StringBuilder("INSERT INTO dbo.__cohesion_schema (revision, part, parts, digest, payload)\n");
        sql.Append(FormattableString.Invariant($"SELECT h.rev, v.part, {parts}, '{schema.Hash}', v.payload\n"))
            .Append("FROM (SELECT COALESCE(MAX(revision), 0) + 1 AS rev FROM dbo.__cohesion_schema) h\n")
            .Append("CROSS JOIN (VALUES\n");
        for (int part = 0; part < parts; part++)
        {
            if (part > 0) { sql.Append(",\n"); }
            int offset = part * ChunkBytes;
            string payload = Convert.ToBase64String(bytes, offset, Math.Min(ChunkBytes, size - offset));
            sql.Append(FormattableString.Invariant($"({part}, '{payload}')"));
        }
        return sql.Append(") AS v(part, payload);\n").ToString();
    }
}
