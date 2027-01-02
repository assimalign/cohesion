using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Opens or creates a declared database, checks its collation and applies or verifies its
/// principals and scripts. The engine keeps the declaration to protect the database against DROP.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlDeclaredDatabase")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlDeclaredDatabase.DebugView))]
internal sealed partial class SqlDeclaredDatabase
{
    private IReadOnlyList<DatabasePrincipalBuilder> _principals = [];

    internal IEnumerable<DatabasePrincipalName> PrincipalNames => _principals.Select(principal => principal.Name);

    private SqlDeclaredDatabase(DatabaseName name, Collation collation, SqlProvisioningMode mode)
    {
        Name = name;
        Collation = collation;
        Mode = mode;
    }

    /// <summary>Gets the database name.</summary>
    internal DatabaseName Name { get; }

    /// <summary>Gets the declared default collation: <see cref="Collation.Binary"/> when the builder left it unset.</summary>
    internal Collation Collation { get; }

    /// <summary>Gets the provisioning mode.</summary>
    internal SqlProvisioningMode Mode { get; }

    internal static SqlDeclaredDatabase Compile(SqlDatabaseBuilder declaration, SqlQueryParserOptions parserOptions)
    {
        var scripts = declaration.DeclaredScripts.ConvertAll(script =>
            CompileScript(declaration.Name, script, parserOptions, supplied: false));
        return new SqlDeclaredDatabase(declaration.Name, declaration.DefaultCollation ?? Collation.Binary, declaration.Provisioning)
        {
            _principals = declaration.Principals,
            _scripts = scripts.AsReadOnly(),
            _suppliers = declaration.ScriptSuppliers.ToArray(),
            _scriptHash = declaration.ScriptSuppliers.Count == 0 ? SqlDeclaredScript.Hash(scripts) : null,
        };
    }

    /// <summary>Runs this declaration during the engine build and checks persisted definitions.</summary>
    internal async ValueTask ProvisionAsync(SqlDatabaseEngine engine, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SqlDatabase database = await OpenOrCreateAsync(engine, cancellationToken).ConfigureAwait(false);

        database.Definitions.EnsureDefinitions(cancellationToken);
        Collation existing = database.Catalog.DefaultCollation;
        if (existing.Id != Collation.Id)
        {
            throw DatabaseException.CreateEngineFailure(SqlProvisioningCodes.CollationMismatch,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DeclaredDatabaseProvisionAsyncFailure, SqlProvisioningCodes.CollationMismatch, engine.Name, Name, existing.Name, Collation.Name));
        }

        if (_suppliers.Length != 0)
        {
            _scripts = await ExpandScriptsAsync(database, engine.ParserOptions, cancellationToken).ConfigureAwait(false);
            _suppliers = []; // The engine retains the declaration, but only the build needs the callbacks.
        }
        ValidateScripts(database, cancellationToken);
        if (Mode == SqlProvisioningMode.Verify && database.Principals.FindMissing(_principals, cancellationToken) is { } principal)
        {
            throw DatabaseException.CreateEngineFailure(SqlProvisioningCodes.Unverified,
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.VerifyMissingPrincipal, engine.Name, Name, principal.Name));
        }
        database.ApplyPrincipals(_principals, cancellationToken);
        await ApplyScriptsAsync(database, cancellationToken).ConfigureAwait(false);

        if (database.Definitions.FindUnresolved(cancellationToken) is { } unresolved)
        {
            var failure = unresolved.Error;
            throw new DatabaseException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DeclaredDatabaseProvisionAsyncFailure2, engine.Name, Name, failure.Message),
                failure.Diagnostics, failure);
        }

        // The same rule for a column of a domain (phase E3): the database opens and writes to the
        // column fail, but the application that declares the database removed the domain.
        if (database.Definitions.FindUnresolvedDomain(cancellationToken) is { } domain)
        {
            var failure = SqlEvaluationException.UnregisteredDomain(domain);
            throw new DatabaseException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DeclaredDatabaseProvisionAsyncFailure3, engine.Name, Name, domain.Describe()),
                failure.Diagnostics, failure);
        }
    }

    private async ValueTask<SqlDatabase> OpenOrCreateAsync(SqlDatabaseEngine engine, CancellationToken cancellationToken)
    {
        if (engine.TryGetDatabase(Name, out SqlDatabase? open))
        {
            return open;
        }

        try
        {
            return await engine.OpenDatabaseAsync(Name, cancellationToken).ConfigureAwait(false);
        }
        catch (DatabaseNotFoundException missing)
        {
            if (Mode == SqlProvisioningMode.Verify)
            {
                string refusal = missing.Diagnostics[0].Code switch
                {
                    "CK03002" => ErrorMessages.DatabaseOpenOrCreateAsyncFailure,
                    "CS03401" => ErrorMessages.VerifyCreationIncomplete,
                    _ => ErrorMessages.VerifyOpenFailed
                };
                throw new DatabaseException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, refusal, SqlProvisioningCodes.Drift, engine.Name, Name, missing.Message),
                    missing.Diagnostics, missing);
            }
        }

        // The first launch: the database is born on the declared collation.
        return await engine.CreateDatabaseAsync(Name, Collation, cancellationToken).ConfigureAwait(false);
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlDeclaredDatabase value)
        {
            _ = value;
        }
    }
}
