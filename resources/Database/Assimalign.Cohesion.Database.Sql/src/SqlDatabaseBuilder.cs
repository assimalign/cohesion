using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql;

/// <summary>
/// Declares one database of a SQL engine: its default collation, its principals, its scripts and
/// how the engine's build provisions it. Created by
/// <see cref="SqlDatabaseEngineBuilder.AddDatabase(string, Action{SqlDatabaseBuilder}?)"/>.
/// </summary>
/// <remarks>
/// <para>
/// The database level of the three composition levels (B1 of the engine extensibility design,
/// owner decision 52 of 2026-10-09): it owns one database and never an engine setting. The engine
/// builder's <see cref="SqlDatabaseEngineBuilder.Build"/> parses static scripts before any
/// file is touched, then opens or creates the database and provisions it before it returns.
/// </para>
/// <para>
/// Every member refuses a change once the engine builder's one build has begun. Sealed, with an
/// internal constructor (<c>database-area.md</c>, rule 1).
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlDatabaseBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.SqlDatabaseBuilder.DebugView))]
public sealed class SqlDatabaseBuilder
{
    private readonly SqlDatabaseEngineBuilder _engine;
    private readonly DatabaseName _name;
    private readonly DatabasePrincipalDeclarations _principals;
    private Collation? _defaultCollation;
    private SqlProvisioningMode _provisioning = SqlProvisioningMode.Apply;

    internal const int MaximumScriptNameLength = 128;
    internal List<SqlScript> DeclaredScripts { get; } = [];
    internal List<SqlScriptSupplier> ScriptSuppliers { get; } = [];
    internal IReadOnlyList<DatabasePrincipalBuilder> Principals => _principals.Principals;

    /// <summary>Initializes the declaration of one database of an engine builder.</summary>
    /// <param name="engine">The engine builder the database belongs to.</param>
    /// <param name="name">The database name.</param>
    internal SqlDatabaseBuilder(SqlDatabaseEngineBuilder engine, DatabaseName name)
    {
        _engine = engine;
        _name = name;
        _principals = new DatabasePrincipalDeclarations(name, engine.EnsureMutable);
    }

    /// <summary>Gets the database name, written once as the first argument of <c>AddDatabase</c>.</summary>
    public DatabaseName Name => _name;

    /// <summary>
    /// Gets or sets the collation the database's string columns inherit when they name none;
    /// <see cref="Collation.Binary"/> when unset.
    /// </summary>
    /// <remarks>
    /// A database is created with it, and an existing database keeps the collation it was created
    /// with: a key's collation id is persisted in it. The build refuses an existing database whose
    /// collation is not this one (<c>CS03102</c>, owner decision 56 of 2026-10-09), an unset value
    /// meaning <see cref="Collation.Binary"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The engine builder's build has begun.</exception>
    public Collation? DefaultCollation
    {
        get => _defaultCollation;
        set
        {
            _engine.EnsureMutable();
            _defaultCollation = value;
        }
    }

    /// <summary>
    /// Gets or sets how the build provisions the database: <see cref="SqlProvisioningMode.Apply"/>,
    /// the default, or <see cref="SqlProvisioningMode.Verify"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The engine builder's build has begun.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined mode.</exception>
    public SqlProvisioningMode Provisioning
    {
        get => _provisioning;
        set
        {
            _engine.EnsureMutable();
            if (value is not (SqlProvisioningMode.Apply or SqlProvisioningMode.Verify))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, ErrorMessages.SqlDatabaseBuilderFailure);
            }

            _provisioning = value;
        }
    }

    /// <summary>
    /// Declares a principal of the database: one role for one subject, or for one group, of an
    /// outside issuer.
    /// </summary>
    /// <param name="name">The name of the principal, unique in the database ignoring case.</param>
    /// <param name="role">The role of the principal in the database.</param>
    /// <param name="configure">
    /// Chooses the subject or the group, as in
    /// <c>principal => principal.FromExternal("https://id.example", "svc-deploy")</c>. Invoked once,
    /// before this method returns.
    /// </param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// <para>
    /// The build stores the principal in the database, before a server starts. A server gives an
    /// authenticated caller the highest role of the principals that stand for it or for one of its
    /// groups, and refuses a caller that none stands for. Only
    /// <see cref="DatabaseAuthenticator.AllowAll"/> makes every caller an owner.
    /// </para>
    /// <para>
    /// A later build changes the stored principal to what the program declares then. A principal
    /// that the program declares no more stays stored with its role, and each build writes a
    /// warning event about it.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="name"/> is the default value.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="role"/> is <see cref="DatabaseRole.None"/> or not a defined role.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The engine builder's build has begun, <paramref name="configure"/> chose neither a subject nor a group, or
    /// the database already declares a principal with the same name, subject or group.
    /// </exception>
    public SqlDatabaseBuilder AddPrincipal(DatabasePrincipalName name, DatabaseRole role, Action<DatabasePrincipalBuilder> configure)
    {
        _principals.Add(name, role, configure);
        return this;
    }

    /// <summary>
    /// Declares a forward-only script, executed in declaration order during the build.
    /// </summary>
    /// <param name="name">A stable, case-sensitive name, at most 128 characters.</param>
    /// <param name="sql">The exact SQL body whose UTF-8 SHA-256 is persisted.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The name or SQL is blank, or the name is duplicated or too long.</exception>
    /// <exception cref="InvalidOperationException">The engine builder's build has begun.</exception>
    /// <remarks>
    /// Scripts run inline during the engine build, interleaved with the results of <see cref="Scripts"/>
    /// in registration order. Each statement commits with its receipt.
    /// An interrupted script resumes after its committed prefix. A build that refuses a script
    /// throws <see cref="SqlScriptException"/>, including <c>CS03201</c> for a changed body.
    /// </remarks>
    public SqlDatabaseBuilder Script(string name, string sql)
    {
        _engine.EnsureMutable();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        if (name.Length > MaximumScriptNameLength || DeclaredScripts.Exists(script => script.Name == name))
        {
            throw new ArgumentException(ErrorMessages.SqlDatabaseBuilderScriptArgument, nameof(name));
        }
        DeclaredScripts.Add(new SqlScript(name, sql));
        return this;
    }

    /// <summary>
    /// Registers a callback that supplies zero or more named scripts after the database opens.
    /// </summary>
    /// <param name="supply">
    /// Receives a borrowed session, a snapshot of all recorded scripts for this database in
    /// ordinal name order, and the build cancellation token. Returns the scripts in execution order.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="supply"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The engine builder's build has begun.</exception>
    /// <remarks>
    /// <para>
    /// Suppliers run once each in registration order, before the build
    /// executes any script for this database. Each receives a fresh ordinary session. Use it only
    /// for reads, finish all operations before returning and do not retain it. This is a caller
    /// obligation. The engine disposes the session when the callback finishes.
    /// </para>
    /// <para>
    /// The snapshot includes static and supplied scripts from earlier builds, even names omitted
    /// this time. An incomplete receipt can represent zero committed statements. Return the same
    /// name and exact body to resume after the committed prefix. Omitting it leaves the receipt alone.
    /// </para>
    /// <para>
    /// Results occupy this call's position among <see cref="Script"/> and other suppliers. The
    /// build checks the entire expanded declaration before running any script. Names must be
    /// unique across all results and static scripts. A null list or invalid entry fails the build
    /// with <see cref="SqlScriptException"/>. Verify also invokes suppliers and requires matching
    /// complete receipts without executing scripts. Supplier exceptions propagate to the builder.
    /// Cancellation stops further work and preserves already committed statements.
    /// </para>
    /// </remarks>
    public SqlDatabaseBuilder Scripts(
        Func<SqlDatabaseSession, IReadOnlyList<SqlScriptReceipt>, CancellationToken, ValueTask<IReadOnlyList<SqlScript>>> supply)
    {
        _engine.EnsureMutable();
        ArgumentNullException.ThrowIfNull(supply);
        ScriptSuppliers.Add(new SqlScriptSupplier(DeclaredScripts.Count, supply));
        return this;
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.SqlDatabaseBuilder _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.SqlDatabaseBuilder value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.DatabaseName Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Types.Collation? DefaultCollation => _target.DefaultCollation;
        public global::Assimalign.Cohesion.Database.Sql.SqlProvisioningMode Provisioning => _target.Provisioning;
    }
}
