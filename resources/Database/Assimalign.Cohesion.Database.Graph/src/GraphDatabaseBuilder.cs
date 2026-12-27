using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database.Graph;

/// <summary>
/// Declares one database and the work the engine build performs before it returns.
/// Configure it through <see cref="GraphDatabaseEngineBuilder.AddDatabase"/>.
/// </summary>
// Deviates from the interface-first rule per database-area.md. Engine builders are concrete.
[global::System.Diagnostics.DebuggerDisplay("GraphDatabaseBuilder {Name,nq} ({Provisioning})")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(GraphDatabaseBuilder.DebugView))]
public sealed class GraphDatabaseBuilder
{
    private readonly Action _ensureMutable;
    private readonly DatabasePrincipalDeclarations _principals;
    private readonly List<GraphDeclaredScript> _scripts = [];
    private GraphProvisioningMode _provisioning;

    internal GraphDatabaseBuilder(DatabaseName name, Action ensureMutable)
    {
        Name = name;
        _ensureMutable = ensureMutable;
        _principals = new DatabasePrincipalDeclarations(name, ensureMutable);
    }

    /// <summary>
    /// Gets the name of the declared database.
    /// </summary>
    public DatabaseName Name { get; }

    /// <summary>
    /// Gets or sets how the build handles a missing database and pending statements.
    /// The default is <see cref="GraphProvisioningMode.Apply"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The engine build has begun.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined mode.</exception>
    public GraphProvisioningMode Provisioning
    {
        get => _provisioning;
        set
        {
            _ensureMutable();
            if (!Enum.IsDefined(value)) { throw new ArgumentOutOfRangeException(nameof(value)); }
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
    /// The engine build has begun, <paramref name="configure"/> chose neither a subject nor a group, or
    /// the database already declares a principal with the same name, subject or group.
    /// </exception>
    public GraphDatabaseBuilder AddPrincipal(DatabasePrincipalName name, DatabaseRole role, Action<DatabasePrincipalBuilder> configure)
    {
        _principals.Add(name, role, configure);
        return this;
    }

    /// <summary>
    /// Registers one GQL statement to run once on this database, in order with the other scripts and callbacks.
    /// </summary>
    /// <param name="name">A case-sensitive name of at most 128 characters, unique in this database.</param>
    /// <param name="gql">One statement that commits by itself. A new database runs it on an empty graph.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// The statement and its catalog record commit together. A later build skips the same text
    /// and refuses a change under the same name, except for line endings. Verify refuses a pending script.
    /// A script can change declared definitions. Objects it creates are ad hoc.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The name or statement is null.</exception>
    /// <exception cref="ArgumentException">The name or statement is blank, or the name is too long or already registered.</exception>
    /// <exception cref="InvalidOperationException">The engine build has begun.</exception>
    public GraphDatabaseBuilder Script(string name, string gql)
    {
        _ensureMutable();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (gql is null)
        {
            throw new ArgumentNullException(nameof(gql), string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScriptTextBlank, name));
        }
        if (name.Length > GraphScriptRecord.MaximumNameLength || _scripts.Exists(script => script.Record?.Name == name))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScriptNameInvalid, name), nameof(name));
        }
        if (string.IsNullOrWhiteSpace(gql))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScriptTextBlank, name), nameof(gql));
        }
        _scripts.Add(new GraphDeclaredScript(name, gql));
        return this;
    }

    /// <summary>
    /// Registers a callback that supplies GQL statements for this database at build time.
    /// </summary>
    /// <param name="script">
    /// Receives a fresh ordinary session and the build token. The session closes when the callback
    /// returns. Supply one statement per entry, or an empty list when no work is needed.
    /// </param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// The build asks each callback once, in registration order. In Apply mode it runs the
    /// returned statements as the declaration before asking the next callback. Each statement
    /// commits independently. A failure leaves completed statements in place and the next build
    /// asks the callbacks again. In Verify mode any pending statement fails the build.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="script"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The engine build has begun.</exception>
    public GraphDatabaseBuilder Script(Func<GraphDatabaseSession, CancellationToken, ValueTask<IReadOnlyList<string>>> script)
    {
        _ensureMutable();
        ArgumentNullException.ThrowIfNull(script);
        _scripts.Add(new GraphDeclaredScript(script));
        return this;
    }

    internal IReadOnlyList<DatabasePrincipalBuilder> Principals => _principals.Principals;
    internal IReadOnlyList<GraphDeclaredScript> Scripts => _scripts;

    private sealed class DebugView
    {
        private readonly GraphDatabaseBuilder _builder;

        public DebugView(GraphDatabaseBuilder builder) => _builder = builder;

        public DatabaseName Name => _builder.Name;
        public GraphProvisioningMode Provisioning => _builder.Provisioning;
    }
}
