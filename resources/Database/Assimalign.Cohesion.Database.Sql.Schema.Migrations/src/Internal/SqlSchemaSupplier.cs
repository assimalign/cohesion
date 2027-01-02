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
            if (SqlChangeLogHistory.OwnsDatabase(receipts))
            { throw SqlSchemaTransition.Failure("CS03105", ErrorMessages.SchemaLogRequired); }
            desired = declaration.Compile();
            var tables = await ObjectsAsync(session,
                "SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.TABLES", token).ConfigureAwait(false);
            bool recorded = tables.TryGetValue("dbo", out var dbo) && dbo.Contains(SqlSchemaHistory.Table);
            // Only a transition's INSERT needs the highest run and position.
            var log = receipts.FirstOrDefault(receipt => receipt.Name == SqlChangeLogHistory.CreateTableScript);
            bool hasChangeTable = dbo?.Contains(SqlChangeLogHistory.Table) == true;
            SqlChangeLogHistory.CheckBootstrap(hasChangeTable, log);
            if (log is { IsComplete: false } && mode == SqlProvisioningMode.Verify)
            { throw SqlSchemaTransition.Failure("CS03202", ErrorMessages.ChangeLogTableInterrupted); }
            var history = await SqlSchemaHistory.ReadAsync(session, receipts, recorded, token)
                .ConfigureAwait(false);
            source = history.Current;
            SqlSchemaHistory.CheckSize(desired);
            CheckReserved(desired);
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
                if (source?.Hash == desired.Hash)
                { return log is { IsComplete: false } ? [SqlChangeLogHistory.Bootstrap] : []; }
                if (mode == SqlProvisioningMode.Verify)
                { throw SqlSchemaTransition.Failure("CS03103", ErrorMessages.SchemaDrift); }
                step = new SqlSchemaTransition(history.Revision, source?.Hash, desired.Hash);
            }

            var script = Compile(step, source, desired, token, out var plan);
            if (history.Pending is null && !plan.IsEmpty)
            {
                // Never suppress SQL for an existing object on retry. Only the receipt decides
                // which statements already committed.
                await CheckNewObjectsAsync(session, tables, source, plan, token).ConfigureAwait(false);
            }
            return hasChangeTable ? [script] : [SqlChangeLogHistory.Bootstrap, script];
        }
        catch (DatabaseException error) when (error is SqlSchemaMigrationException or SqlSchemaValidationException or DatabaseParseException ||
            error.Diagnostics is [{ Code: { } code }, ..] && code.StartsWith("CS01", StringComparison.Ordinal))
        {
            string message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.SchemaFailure, session.Database.Engine.Name,
                session.Database.Name, source?.Hash ?? "-", desired?.Hash ?? "-", error.Message);
            throw new SqlSchemaMigrationException(message, error.Diagnostics, error);
        }
    }

    internal static void CheckReserved(SqlCompiledSchema desired)
    {
        foreach (var table in desired.Tables)
        {
            if (table.Schema != "dbo") { continue; }
            if (string.Equals(table.Name, SqlSchemaHistory.Table, StringComparison.OrdinalIgnoreCase))
            { throw SqlSchemaTransition.Failure("CS03101", ErrorMessages.SchemaReserved); }
            if (string.Equals(table.Name, SqlChangeLogHistory.Table, StringComparison.OrdinalIgnoreCase))
            { throw SqlSchemaTransition.Failure("CS03101", ErrorMessages.ChangeTableReserved); }
        }
    }

    internal static SqlScript Compile(SqlSchemaTransition step, SqlCompiledSchema? source, SqlCompiledSchema desired,
        CancellationToken token, out SqlSchemaMigrationPlan plan)
    {
        var body = new StringBuilder();
        plan = SqlSchemaMigrationPlanner.PlanForScript(source, desired, (_, statement) =>
        {
            token.ThrowIfCancellationRequested();
            body.Append(statement).Append('\n');
        });
        string name = step.Name;
        token.ThrowIfCancellationRequested();
        // Keep only the plan's SQL in the audit row. The document INSERT must remain
        // last so an interrupted transition can still recover from the previous revision.
        if (!plan.IsEmpty) { body.Append(SqlChangeLogHistory.Migration(step.Revision + 1, body.ToString(), desired.Hash)); }
        if (source is null) { body.Insert(0, bootstrap); }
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

    internal static ValueTask<Dictionary<string, HashSet<string>>> BaseTablesAsync(
        SqlDatabaseSession session, CancellationToken token = default)
        => ObjectsAsync(session, "SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE'", token);

    // Catalog comparisons use identifier semantics even when the database collation is binary.
    private static async ValueTask<Dictionary<string, HashSet<string>>> ObjectsAsync(
        SqlDatabaseSession session, string query, CancellationToken token, string? schema = null)
    {
        var objects = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        await using var rows = (DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: token).ConfigureAwait(false);
        await foreach (var row in rows.GetRowsAsync(token).ConfigureAwait(false))
        {
            string owner = (string)row.GetValue(0)!;
            if (schema is not null && !StringComparer.OrdinalIgnoreCase.Equals(schema, owner)) { continue; }
            string parent = schema is null ? owner : (string)row.GetValue(1)!;
            if (!objects.TryGetValue(parent, out var entries))
            {
                objects.Add(parent, entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }
            entries.Add((string)row.GetValue(schema is null ? 1 : 2)!);
        }
        return objects;
    }

    private static async ValueTask CheckNewObjectsAsync(SqlDatabaseSession session, Dictionary<string, HashSet<string>> tables,
        SqlCompiledSchema? source, SqlSchemaMigrationPlan plan, CancellationToken token)
    {
        var names = StringComparer.OrdinalIgnoreCase;
        HashSet<string>? types = null;
        HashSet<string>? schemas = null;
        var indexes = new Dictionary<string, Dictionary<string, HashSet<string>>>(names);
        foreach (var op in plan.Operations)
        {
            token.ThrowIfCancellationRequested();
            string schema = op.SchemaName;
            if (op.Kind == Kind.AddSchema)
            {
                schemas ??= await NamesAsync(session, "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA", token).ConfigureAwait(false);
                if (schemas.Contains(schema)) { throw Collision(op.Kind, schema); }
                continue;
            }
            if (op.Kind == Kind.AddDomain)
            {
                types ??= await NamesAsync(session, "SELECT TYPE_NAME FROM COHESION_SCHEMA.TYPES", token).ConfigureAwait(false);
                if (types.Contains(op.ObjectName)) { throw Collision(op.Kind, op.ObjectName); }
                continue;
            }
            if (op.Kind is not (Kind.AddTable or Kind.AddIndex or Kind.AddConstraint or Kind.AlterTable or Kind.DropSchema)) { continue; }
            tables.TryGetValue(schema, out var existing);
            if (op.Kind == Kind.DropSchema)
            {
                var declared = source!.Tables.Where(table => names.Equals(table.Schema, schema))
                    .ToDictionary(table => table.Name, names);
                foreach (var table in existing ?? [])
                {
                    if (!declared.ContainsKey(table)) { throw UndeclaredObject(schema, table); }
                }
                var sequences = await ObjectsAsync(session,
                    "SELECT SEQUENCE_SCHEMA, SEQUENCE_NAME FROM INFORMATION_SCHEMA.SEQUENCES", token).ConfigureAwait(false);
                if (sequences.TryGetValue(schema, out var localSequences))
                { throw UndeclaredObject(schema, localSequences.First()); }
                var children = await IndexesAsync(session, schema, token).ConfigureAwait(false);
                foreach (var (table, objects) in children)
                {
                    if (!declared.TryGetValue(table, out var definition)) { throw UndeclaredObject(schema, table); }
                    foreach (var child in objects)
                    {
                        if (!names.Equals(child, definition.PrimaryKey?.Name) &&
                            !definition.Indexes.Any(index => names.Equals(index.Name, child)) &&
                            !definition.Constraints.Any(constraint => names.Equals(constraint.Name, child)))
                        { throw UndeclaredObject(schema, $"{table}.{child}"); }
                    }
                }
                continue;
            }
            string parent = op.ParentName ?? op.ObjectName;
            if (existing is null || !existing.Contains(parent)) { continue; }
            if (op.Kind == Kind.AddTable) { throw Collision(op.Kind, $"{schema}.{parent}"); }
            string name = op.Kind == Kind.AlterTable ? op.Table!.PrimaryKey!.Name : op.ObjectName;
            if (!indexes.TryGetValue(schema, out var local))
            {
                local = await IndexesAsync(session, schema, token).ConfigureAwait(false);
                indexes.Add(schema, local);
            }
            if (local.TryGetValue(parent, out var entries) && entries.Contains(name) &&
                !plan.Operations.Any(drop => drop.Kind is Kind.DropIndex or Kind.DropConstraint &&
                    names.Equals(drop.SchemaName, schema) && names.Equals(drop.ParentName, parent) &&
                    names.Equals(drop.ObjectName, name)))
            { throw Collision(op.Kind, $"{schema}.{parent}.{name}"); }
        }
    }

    private static ValueTask<Dictionary<string, HashSet<string>>> IndexesAsync(
        SqlDatabaseSession session, string schema, CancellationToken token)
        => ObjectsAsync(session, "SELECT TABLE_SCHEMA, TABLE_NAME, INDEX_NAME FROM COHESION_SCHEMA.INDEXES " +
            "UNION ALL SELECT TABLE_SCHEMA, TABLE_NAME, CONSTRAINT_NAME FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS",
            token, schema);

    private static SqlSchemaMigrationException Collision(Kind kind, string name)
        => SqlSchemaTransition.Failure("CS03204", ErrorMessages.SchemaCollision, kind, name);

    private static SqlSchemaMigrationException UndeclaredObject(string schema, string name)
        => SqlSchemaTransition.Failure("CS03204", ErrorMessages.SchemaDropBlocked, schema, name);
}
