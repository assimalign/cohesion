using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql;

/// <summary>
/// Declares one database of a SQL engine: its default collation, its typed schema and how the
/// engine's build provisions it. Created by
/// <see cref="SqlDatabaseEngineBuilder.AddDatabase(string, Action{SqlDatabaseBuilder}?)"/>.
/// </summary>
/// <remarks>
/// <para>
/// The database level of the three composition levels (B1 of the engine extensibility design,
/// owner decision 52 of 2026-10-09): it owns one database and never an engine setting. The engine
/// builder's <see cref="SqlDatabaseEngineBuilder.Build"/> compiles the declared schema before any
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
    private Collation? _defaultCollation;
    private SqlProvisioningMode _provisioning = SqlProvisioningMode.Apply;
    private SqlSchema? _schema;
    private bool _runMigrationsInline;

    internal const int MaximumScriptNameLength = 128;
    internal List<SqlScript> DeclaredScripts { get; } = [];
    internal List<SqlScriptSupplier> ScriptSuppliers { get; } = [];

    /// <summary>Initializes the declaration of one database of an engine builder.</summary>
    /// <param name="engine">The engine builder the database belongs to.</param>
    /// <param name="name">The database name.</param>
    internal SqlDatabaseBuilder(SqlDatabaseEngineBuilder engine, DatabaseName name)
    {
        _engine = engine;
        _name = name;
    }

    /// <summary>Gets the database name, written once as the first argument of <c>AddDatabase</c>.</summary>
    public DatabaseName Name => _name;

    /// <summary>Gets or sets whether every migration step runs inside Build. The default is false.</summary>
    /// <remarks>By default, data-scaling steps on populated tables run in the engine's provisioning worker.</remarks>
    /// <exception cref="InvalidOperationException">The engine builder's build has begun.</exception>
    public bool RunMigrationsInline
    {
        get => _runMigrationsInline;
        set
        {
            _engine.EnsureMutable();
            _runMigrationsInline = value;
        }
    }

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
    /// Gets the declared schema, or null when the database is only ensured to exist.
    /// </summary>
    internal SqlSchema? DeclaredSchema => _schema;

    /// <summary>
    /// Declares the database's schema inline, named for the database. The <c>Sdk.Database</c>
    /// extractor reads this call to emit the database's schema artifact without running the
    /// program.
    /// </summary>
    /// <param name="declare">Declares the schema.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="declare"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The engine builder's build has begun, or the database already declares a schema.
    /// </exception>
    /// <remarks>
    /// With <c>CohesionDatabaseProject=true</c>, <c>Sdk.Database</c> reads this call only when it is
    /// made directly on the <see cref="SqlDatabaseEngineBuilder.AddDatabase(string, Action{SqlDatabaseBuilder}?)"/>
    /// callback's own parameter, with an inline lambda and a constant database name (otherwise the
    /// build fails with <c>COHDBSDK102</c> or <c>COHDBSDK103</c>). Declare a reusable or
    /// helper-built schema as a <see cref="SqlSchema.Create(string, Action{SqlSchemaBuilder})"/> value
    /// instead. The SDK writes one artifact per database name, so with it a database name is
    /// unique across every engine of the project (<c>COHDBSDK101</c>), and a principal, which every
    /// engine build refuses, fails the project's build (<c>COHDBSDK108</c>).
    /// </remarks>
    public SqlDatabaseBuilder Schema(Action<SqlSchemaBuilder> declare)
    {
        _engine.EnsureMutable();
        ArgumentNullException.ThrowIfNull(declare);
        ThrowIfSchemaDeclared();
        _schema = SqlSchema.Create(_name, declare);
        return this;
    }

    /// <summary>
    /// Declares the database's schema from a reusable declaration, whose name must be the
    /// database's (ignoring case, as database names compare).
    /// </summary>
    /// <param name="schema">The schema declaration.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> is null.</exception>
    /// <exception cref="ArgumentException">The schema names another database.</exception>
    /// <exception cref="InvalidOperationException">
    /// The engine builder's build has begun, or the database already declares a schema.
    /// </exception>
    public SqlDatabaseBuilder Schema(SqlSchema schema)
    {
        _engine.EnsureMutable();
        ArgumentNullException.ThrowIfNull(schema);
        if (new DatabaseName(schema.Name) != _name)
        {
            throw new ArgumentException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlDatabaseBuilderSchemaArgument, schema.Name, _name),
                nameof(schema));
        }

        ThrowIfSchemaDeclared();
        _schema = schema;
        return this;
    }

    /// <summary>
    /// Declares a forward-only script, executed in declaration order after the typed schema.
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
    /// Suppliers run once each in registration order, before the build applies the typed schema or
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

    private void ThrowIfSchemaDeclared()
    {
        if (_schema is not null)
        {
            throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BuilderThrowIfSchemaDeclaredFailure, _name));
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.SqlDatabaseBuilder _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.SqlDatabaseBuilder value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.DatabaseName Name => _target.Name;
        public bool RunMigrationsInline => _target.RunMigrationsInline;
        public global::Assimalign.Cohesion.Database.Types.Collation? DefaultCollation => _target.DefaultCollation;
        public global::Assimalign.Cohesion.Database.Sql.SqlProvisioningMode Provisioning => _target.Provisioning;
    }
}
