using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Internal;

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
    private readonly List<GraphDeclaredScript> _scripts = [];
    private GraphProvisioningMode _provisioning;

    internal GraphDatabaseBuilder(DatabaseName name, Action ensureMutable)
    {
        Name = name;
        _ensureMutable = ensureMutable;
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

    internal IReadOnlyList<GraphDeclaredScript> Scripts => _scripts;

    private sealed class DebugView
    {
        private readonly GraphDatabaseBuilder _builder;

        public DebugView(GraphDatabaseBuilder builder) => _builder = builder;

        public DatabaseName Name => _builder.Name;
        public GraphProvisioningMode Provisioning => _builder.Provisioning;
    }
}
