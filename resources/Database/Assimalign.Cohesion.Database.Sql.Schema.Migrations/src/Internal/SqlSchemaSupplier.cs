using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

using Kind = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationOperationKind;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

internal static class SqlSchemaSupplier
{
    private const string bootstrap = "CREATE TABLE dbo.__cohesion_schema (revision BIGINT NOT NULL, part INT NOT NULL, " +
        "parts INT NOT NULL, digest VARCHAR(64) NOT NULL, payload TEXT NOT NULL, PRIMARY KEY (revision, part));\n";

    internal static async ValueTask<IReadOnlyList<SqlScript>> SupplyAsync(SqlDatabaseSession session,
        IReadOnlyList<SqlScriptReceipt> receipts, SqlSchema declaration, SqlProvisioningMode mode, CancellationToken token)
    {
        SqlCompiledSchema? desired = null;
        SqlCompiledSchema? source = null;
        try
        {
            token.ThrowIfCancellationRequested();
            desired = declaration.Compile();
            var objects = await NamesAsync(session,
                "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = 'dbo'", token).ConfigureAwait(false);
            var history = await SqlSchemaHistory.ReadAsync(session, receipts, objects.Contains(SqlSchemaHistory.Table), token)
                .ConfigureAwait(false);
            source = history.Current;
            SqlSchemaHistory.CheckSize(desired);
            foreach (var table in desired.Tables)
            {
                if (string.Equals(table.Name, SqlSchemaHistory.Table, StringComparison.OrdinalIgnoreCase))
                { throw SqlSchemaTransition.Failure("CS03101", ErrorMessages.SchemaReserved); }
                foreach (var column in table.Columns)
                {
                    if (column.CustomType is { } type && session.Database.Engine.Types.Find(type) is { IsDomain: true } native &&
                        native.Storage.Type != column.Type)
                    {
                        throw SqlSchemaTransition.Failure("CS02055", ErrorMessages.DomainStorageMismatch,
                            table.Name, column.Name, type, native.Storage.Type, column.Type);
                    }
                }
            }
            foreach (var domain in desired.Types)
            {
                if (session.Database.Engine.Types.Find(domain.Name) is not null)
                { throw Collision(Kind.AddDomain, domain.Name); }
            }

            SqlSchemaTransition step;
            if (history.Pending is { } pending)
            {
                if (mode == SqlProvisioningMode.Verify || pending.Target != desired.Hash)
                {
                    throw SqlSchemaTransition.Failure("CS03202", ErrorMessages.SchemaPending,
                        pending.Name, pending.Revision, pending.Source ?? "-", pending.Target);
                }
                if (history.Revision == pending.Revision + 1) { source = history.Previous; }
                if (pending.Source != source?.Hash) { throw SqlSchemaTransition.Invalid(pending.Name); }
                step = pending;
            }
            else
            {
                if (source?.Hash == desired.Hash) { return []; }
                if (mode == SqlProvisioningMode.Verify)
                { throw SqlSchemaTransition.Failure("CS03103", ErrorMessages.SchemaDrift); }
                step = new SqlSchemaTransition(history.Revision, source?.Hash, desired.Hash);
            }

            var script = Compile(step, source, desired, token, out var plan);
            if (history.Pending is null)
            {
                // Never suppress SQL for an existing object on retry. Only the receipt decides
                // which statements already committed.
                await CheckNewObjectsAsync(session, objects, plan, token).ConfigureAwait(false);
            }
            return [script];
        }
        catch (DatabaseException error) when (error is SqlSchemaMigrationException or SqlSchemaValidationException or DatabaseParseException ||
            error.Diagnostics is [{ Code: { } code }, ..] && code.StartsWith("CS01", StringComparison.Ordinal))
        {
            string message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.SchemaFailure, session.Database.Engine.Name,
                session.Database.Name, source?.Hash ?? "-", desired?.Hash ?? "-", error.Message);
            throw new SqlSchemaMigrationException(message, error.Diagnostics, error);
        }
    }

    internal static SqlScript Compile(SqlSchemaTransition step, SqlCompiledSchema? source, SqlCompiledSchema desired,
        CancellationToken token, out SqlSchemaMigrationPlan plan)
    {
        var body = new StringBuilder();
        var size = new SqlReceiptSize();
        if (source is null)
        {
            body.Append(bootstrap);
            size.Bootstrap();
        }
        plan = SqlSchemaMigrationPlanner.PlanForScript(source, desired, (op, statement) =>
        {
            token.ThrowIfCancellationRequested();
            size.Add(op);
            body.Append(statement).Append('\n');
        });
        string name = step.Name;
        size.Check(name);
        token.ThrowIfCancellationRequested();
        body.Append(SqlSchemaHistory.Insert(desired));
        string sql = body.ToString();
        if (Encoding.UTF8.GetByteCount(sql) > Array.MaxLength)
        { throw SqlSchemaTransition.Failure("CS03101", ErrorMessages.SchemaScriptTooLarge, name); }
        return new SqlScript(name, sql);
    }

    private static async ValueTask<HashSet<string>> NamesAsync(SqlDatabaseSession session, string query, CancellationToken token)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var rows = (DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: token).ConfigureAwait(false);
        await foreach (var row in rows.GetRowsAsync(token).ConfigureAwait(false)) { names.Add((string)row.GetValue(0)!); }
        return names;
    }

    private static async ValueTask CheckNewObjectsAsync(SqlDatabaseSession session, HashSet<string> tables,
        SqlSchemaMigrationPlan plan, CancellationToken token)
    {
        HashSet<string>? types = null;
        Dictionary<string, HashSet<string>>? indexes = null;
        foreach (var op in plan.Operations)
        {
            token.ThrowIfCancellationRequested();
            if (op.Kind == Kind.AddTable && tables.Contains(op.ObjectName)) { throw Collision(op.Kind, op.ObjectName); }
            if (op.Kind == Kind.AddDomain)
            {
                types ??= await NamesAsync(session, "SELECT TYPE_NAME FROM COHESION_SCHEMA.TYPES", token).ConfigureAwait(false);
                if (types.Contains(op.ObjectName)) { throw Collision(op.Kind, op.ObjectName); }
            }
            if (op.Kind is not (Kind.AddIndex or Kind.AlterTable) || !tables.Contains(op.ParentName ?? op.ObjectName)) { continue; }
            string table = op.ParentName ?? op.ObjectName;
            string name = op.Index?.Name ?? op.Table!.PrimaryKey!.Name;
            indexes ??= await IndexesAsync(session, token).ConfigureAwait(false);
            if (indexes.TryGetValue(table, out var existing) && existing.Contains(name) &&
                !plan.Operations.Any(drop => drop.Kind == Kind.DropIndex &&
                    string.Equals(drop.ParentName, table, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(drop.ObjectName, name, StringComparison.OrdinalIgnoreCase)))
            { throw Collision(op.Kind, $"{table}.{name}"); }
        }
    }

    private static async ValueTask<Dictionary<string, HashSet<string>>> IndexesAsync(SqlDatabaseSession session, CancellationToken token)
    {
        var indexes = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        const string query = "SELECT TABLE_NAME, INDEX_NAME FROM COHESION_SCHEMA.INDEXES WHERE TABLE_SCHEMA = 'dbo'";
        await using var rows = (DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: token).ConfigureAwait(false);
        await foreach (var row in rows.GetRowsAsync(token).ConfigureAwait(false))
        {
            string table = (string)row.GetValue(0)!;
            if (!indexes.TryGetValue(table, out var names))
            { indexes.Add(table, names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)); }
            names.Add((string)row.GetValue(1)!);
        }
        return indexes;
    }

    private static SqlSchemaMigrationException Collision(Kind kind, string name)
        => SqlSchemaTransition.Failure("CS03204", ErrorMessages.SchemaCollision, kind, name);
}
