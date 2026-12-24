using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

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
    private readonly List<Func<GraphDatabaseSession, CancellationToken, ValueTask<IReadOnlyList<string>>>> _scripts = [];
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
        _scripts.Add(script);
        return this;
    }

    internal IReadOnlyList<Func<GraphDatabaseSession, CancellationToken, ValueTask<IReadOnlyList<string>>>> Scripts => _scripts;

    private sealed class DebugView
    {
        private readonly GraphDatabaseBuilder _builder;

        public DebugView(GraphDatabaseBuilder builder) => _builder = builder;

        public DatabaseName Name => _builder.Name;
        public GraphProvisioningMode Provisioning => _builder.Provisioning;
    }
}
