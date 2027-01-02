using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlDeclaredDatabase
{
    private IReadOnlyList<SqlDeclaredScript> _scripts = [];
    private SqlScriptSupplier[] _suppliers = [];
    // Only a fully static declaration can use or publish the constant-time marker.
    private string? _scriptHash;

    private static SqlDeclaredScript CompileScript(DatabaseName database, SqlScript script,
        SqlQueryParserOptions options, bool supplied)
    {
        try
        {
            return new SqlDeclaredScript(script.Name, script.Sql, options) { IsSupplied = supplied };
        }
        catch (DatabaseException error) when (error is not SqlScriptException)
        {
            throw new SqlScriptException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ScriptParseFailure, database, script.Name, error.Message), error);
        }
    }

    private async ValueTask<IReadOnlyList<SqlDeclaredScript>> ExpandScriptsAsync(
        SqlDatabase database, SqlQueryParserOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var recorded = database.Catalog.Scripts;
        var snapshot = new SqlScriptReceipt[recorded.Count];
        for (int i = 0; i < snapshot.Length; i++)
        {
            var receipt = recorded[i];
            snapshot[i] = new SqlScriptReceipt(receipt.Name, receipt.CompletedStatements == receipt.StatementCount);
        }
        Array.Sort(snapshot, static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        var receipts = Array.AsReadOnly(snapshot);

        // Include even the static names that follow the last supplier.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var script in _scripts) { names.Add(script.Name); }
        var expanded = new List<SqlDeclaredScript>(_scripts.Count);
        int next = 0;
        for (int index = 0; index < _suppliers.Length; index++)
        {
            var supplier = _suppliers[index];
            while (next < supplier.PrecedingScriptCount) { expanded.Add(_scripts[next++]); }
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<SqlScript> batch;
            await using (var session = await database.CreateSessionAsync(cancellationToken).ConfigureAwait(false))
            {
                batch = await supplier.Supply(session, receipts, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (batch is null) { throw InvalidResult(ErrorMessages.ScriptSupplierNullList, index); }
            // Consume the list before another callback can reuse or change it.
            for (int item = 0; item < batch.Count; item++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var script = batch[item];
                if (string.IsNullOrWhiteSpace(script.Name) || script.Name.Length > SqlDatabaseBuilder.MaximumScriptNameLength)
                {
                    throw InvalidResult(ErrorMessages.ScriptSupplierInvalidName, index, item);
                }
                if (string.IsNullOrWhiteSpace(script.Sql))
                {
                    throw InvalidResult(ErrorMessages.ScriptSupplierInvalidBody, index, item, script.Name);
                }
                if (!names.Add(script.Name))
                {
                    throw InvalidResult(ErrorMessages.ScriptSupplierDuplicateName, index, item, script.Name);
                }
                expanded.Add(CompileScript(Name, script, options, supplied: true));
            }
        }
        while (next < _scripts.Count) { expanded.Add(_scripts[next++]); }
        cancellationToken.ThrowIfCancellationRequested();
        return expanded.AsReadOnly();

        SqlScriptException InvalidResult(string format, int supplier, int item = 0, string? name = null)
            => new(SqlProvisioningCodes.InvalidScriptDeclaration, string.Format(CultureInfo.CurrentCulture,
                format, Name, supplier + 1, item + 1, name, SqlDatabaseBuilder.MaximumScriptNameLength));
    }

    private bool ScriptsApplied(SqlDatabase database)
        => _scriptHash is not null && database.Catalog.ScriptState is { } state &&
            state.ContentHash == _scriptHash && state.Generation == database.Catalog.DdlGeneration;

    private void ValidateScripts(SqlDatabase database, CancellationToken cancellationToken)
    {
        if (_scripts.Count == 0 || ScriptsApplied(database)) { return; }
        var receipts = database.Catalog.Scripts.ToDictionary(receipt => receipt.Name, StringComparer.Ordinal);
        foreach (var script in _scripts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            receipts.TryGetValue(script.Name, out var receipt);
            if (Mode == SqlProvisioningMode.Verify && script.IsSupplied &&
                (receipt is null || receipt.ContentHash != script.ContentHash || receipt.CompletedStatements != script.Statements.Count))
            {
                throw IncompleteReceipt(script.Name);
            }
            if (receipt is not null && receipt.ContentHash != script.ContentHash)
            {
                throw new SqlScriptException("CS03201", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseValidateScriptsAsyncFailure, script.Name));
            }
            if (receipt is not null)
            {
                if (receipt.StatementCount != script.Statements.Count || receipt.StatementObjects.Count != receipt.CompletedStatements)
                {
                    throw new SqlScriptException("CS03201", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseValidateScriptsAsyncFailure2, script.Name));
                }
                var expected = new string[receipt.CompletedStatements];
                for (int position = 0; position < receipt.CompletedStatements; position++)
                {
                    expected[position] = ScriptTarget(database, script, position, receipt);
                    if (!string.Equals(receipt.StatementObjects[position], expected[position], StringComparison.OrdinalIgnoreCase))
                    {
                        throw new SqlScriptException("CS03201", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseValidateScriptsAsyncFailure3, script.Name, position + 1, expected[position], receipt.StatementObjects[position]));
                    }
                }
                var created = Enumerable.Range(0, receipt.CompletedStatements)
                    .Where(position => script.Statements[position].Statement.SqlExpression is SqlCreateTableExpression or SqlCreateTableAsExpression or SqlCreateIndexExpression { DropExisting: not true } or SqlCreateSchemaExpression or SqlCreateViewExpression)
                    .Select(position => expected[position]).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!created.SetEquals(receipt.Objects))
                {
                    throw new SqlScriptException("CS03201", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseValidateScriptsAsyncFailure4, script.Name));
                }
            }
            if (Mode == SqlProvisioningMode.Verify && (receipt is null || receipt.CompletedStatements != script.Statements.Count))
            {
                throw IncompleteReceipt(script.Name);
            }
        }
    }

    private static SqlScriptException IncompleteReceipt(string name)
        => new(SqlProvisioningCodes.Unverified, string.Format(CultureInfo.CurrentCulture, ErrorMessages.DatabaseValidateScriptsAsyncFailure5, name));

    private async ValueTask ApplyScriptsAsync(SqlDatabase database, CancellationToken cancellationToken)
    {
        if (_scripts.Count == 0 || ScriptsApplied(database) || Mode == SqlProvisioningMode.Verify) { return; }
        using var admission = database.DdlInterlock.EnterApply(Name);
        await using var session = database.CreateSchemaSession(Name, cancellationToken);
        var dataReceipts = await SqlScriptDataReceipt.ReadAsync(database, cancellationToken).ConfigureAwait(false);
        var receipts = database.Catalog.Scripts.ToDictionary(receipt => receipt.Name, StringComparer.Ordinal);
        foreach (var script in _scripts)
        {
            receipts.TryGetValue(script.Name, out var existing);
            int completed = existing?.CompletedStatements ?? 0;
            // Persist the checksum before any effects, including a first DML transaction.
            if (existing is null)
            {
                existing = await database.Catalog.BeginScriptAsync(script.Name, script.ContentHash, script.Statements.Count,
                    cancellationToken).ConfigureAwait(false);
            }
            for (int position = completed; position < script.Statements.Count; position++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var receipt = new SqlCatalogScriptPublication(script.Name, script.ContentHash, script.Statements.Count,
                        existing, database.Catalog.DdlGeneration, ScriptTarget(database, script, position, existing));
                    if (!dataReceipts.Contains((receipt.Name, receipt.ContentHash, receipt.CompletedStatements)))
                    {
                        var request = script.Statements[position];
                        if (request.Statement.SqlExpression is SqlCreateTableExpression create &&
                            database.Catalog.TryGetTable(create.Table.SchemaName ?? SqlPlanner.DefaultSchema, create.Table.TableName, out _))
                        {
                            throw new SqlScriptException(SqlProvisioningCodes.ScriptStatementRefused, string.Format(CultureInfo.CurrentCulture, ErrorMessages.DatabaseApplyScriptsAsyncFailure, script.Name, create.Table.TableName), create.Location);
                        }
                        if (request.Statement.SqlExpression is SqlCreateIndexExpression { DropExisting: not true } index &&
                            database.Catalog.TryGetTable(index.Table.SchemaName ?? SqlPlanner.DefaultSchema, index.Table.TableName, out var indexedTable) &&
                            database.Catalog.TryGetIndex(indexedTable.ObjectId, index.IndexName, out var existingIndex))
                        {
                            throw new SqlPlanningException(SqlProvisioningCodes.ScriptStatementRefused,
                                string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScriptIndexNameCollision,
                                    existingIndex.Name, indexedTable.Schema, indexedTable.Name), index.Location);
                        }
                        if (receipt.ExpectedObject.Length == 0) { SqlCatalog.CheckScriptReceipt(receipt, string.Empty, generationAdvance: 0); }
                        var result = await session.ExecuteScriptAsync(request, receipt, cancellationToken).ConfigureAwait(false);
                        if (result is DatabaseResultSet rows) { await rows.DisposeAsync().ConfigureAwait(false); }
                        if (result.Status != DatabaseResultStatus.Success)
                        {
                            throw new SqlScriptException(SqlProvisioningCodes.ScriptStatementRefused, string.Format(CultureInfo.CurrentCulture, ErrorMessages.DatabaseApplyScriptsAsyncFailure3, script.Name, position + 1), request.Statement.SqlExpression.Location);
                        }
                    }
                    if (receipt.ExpectedObject.Length == 0)
                    {
                        await database.Catalog.CompleteScriptStatementAsync(receipt, cancellationToken).ConfigureAwait(false);
                    }
                    existing = database.Catalog.Scripts.Single(recorded => recorded.Name == script.Name);
                    if (existing.CompletedStatements != position + 1)
                    {
                        throw new SqlScriptException("CS03201", string.Format(CultureInfo.CurrentCulture, ErrorMessages.DatabaseApplyScriptsAsyncFailure4, script.Name, position + 1));
                    }
                }
                catch (DatabaseException failure) when (IsStatementFailure(failure))
                {
                    string message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScriptStatementFailure,
                        script.Name, position + 1, failure.Message);
                    throw new SqlScriptException($"{failure.Diagnostics[0].Code}: {message}", failure);
                }
            }
            if (completed != script.Statements.Count)
            {
                SqlDatabaseEventSource.Log.ScriptApplied(database, script.Name, script.ContentHash);
            }
        }
        if (_scriptHash is not null)
        {
            await database.Catalog.SaveScriptStateAsync(new SqlCatalogScriptState(_scriptHash, database.Catalog.DdlGeneration), cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsStatementFailure(DatabaseException failure)
    {
        if (failure is SqlScriptException or DatabaseOfflineException or DatabaseNotFoundException
            or DatabaseTransactionCommitUnconfirmedException or DatabaseTransactionAbortedException
            or SqlTimeoutException or SqlDataStorageFormatException || SqlDatabase.IsStorageFailure(failure))
        { return false; }

        // A coded failure may have no storage exception in its cause chain. Keep the
        // engine's recovery and retry signals even when they arrive during a statement.
        return !failure.Diagnostics.Any(diagnostic => diagnostic.Code is
            "CS06041" or "CK06003" or "CK06102" or SqlExecutionException.DamagedDefinitionCode
            or "CS06059" or "CS06060" or "CS06061" or "CS06062" // Persisted catalog or format
            or "CK05001" or "CK05003" or "CK05004" or "CK05005" // Engine temp space, damage or I/O
            or SqlDatabaseTransaction.AbortedCode or "CK04009" or "CK07004" // Abort, incomplete undo or closed session
            or SqlExecutionException.InternalErrorCode);
    }

    private static string ScriptTarget(SqlDatabase database, SqlDeclaredScript script, int position, SqlCatalogScript receipt)
    {
        bool recorded = position < receipt.CompletedStatements;
        var expression = script.Statements[position].Statement.SqlExpression;
        if (expression is SqlAlterTableExpression { Action: SqlAlterDropConstraintAction drop } alter)
        {
            string index = SqlObjectIdentity.Index(alter.Table.SchemaName ?? SqlPlanner.DefaultSchema, alter.Table.TableName, drop.ConstraintName);
            // UNIQUE is represented by an index. For completed statements either this exact
            // index or the containing table (CHECK/FK) is a legitimate DROP CONSTRAINT target.
            if (recorded ? string.Equals(receipt.StatementObjects[position], index, StringComparison.OrdinalIgnoreCase)
                : database.Catalog.TryGetTable(alter.Table.SchemaName ?? SqlPlanner.DefaultSchema, alter.Table.TableName, out var table) &&
                  !table.Constraints.Any(constraint => constraint.Name.Equals(drop.ConstraintName, StringComparison.OrdinalIgnoreCase)) &&
                  database.Catalog.TryGetIndex(table.ObjectId, drop.ConstraintName, out var unique) && unique.IsUnique)
            {
                return index;
            }
        }
        return script.ObjectKey(position, Resolve);

        SqlType Resolve(string name, int parameter)
        {
            if (SqlTypeCatalog.Standard.Resolve(name, out string? builtinError) is { } builtin && builtinError is null) { return builtin; }
            // A domain may have been dropped and its CREATE script removed from code. The
            // catalog captured CREATE's definition or DROP's resolved requested parameter names,
            // paired with the actual mutation's storage signature, so historical identity needs
            // no live type registration.
            if (recorded && parameter < receipt.StatementParameterTypes[position].Count &&
                SqlTypeRules.TrySplit(name, out _, out int? first, out int? second) && first is null && second is null &&
                SqlTypeRules.SameTypeName(receipt.StatementParameterTypes[position][parameter], name))
            {
                string target = receipt.StatementObjects[position];
                int opening = target.LastIndexOf('(');
                if (opening >= 0 && target.EndsWith(')'))
                {
                    string[] types = target[(opening + 1)..^1].Split(',');
                    if (parameter < types.Length && int.TryParse(types[parameter], NumberStyles.None, CultureInfo.InvariantCulture, out int storage) &&
                        storage > (int)DatabaseType.Null && storage <= (int)DatabaseType.Character)
                    {
                        return SqlType.ForStorage(new DatabaseTypeInfo((DatabaseType)storage));
                    }
                }
            }
            if (database.Definitions.Functions.Types.Resolve(name, out string? error) is { } type && error is null) { return type; }
            throw new SqlScriptException("CS03201", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DeclaredDatabaseScriptTargetFailure, script.Name, position + 1, name), expression.Location);
        }
    }
}
