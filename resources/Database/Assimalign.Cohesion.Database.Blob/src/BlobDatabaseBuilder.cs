using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Blob;

/// <summary>
/// Declares the named containers the engine provisions for one Blob database.
/// </summary>
[DebuggerDisplay("BlobDatabaseBuilder {Name,nq}")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class BlobDatabaseBuilder
{
    private readonly HashSet<string> _containers = new(StringComparer.Ordinal);
    private bool _configured;

    internal BlobDatabaseBuilder(DatabaseName name)
    {
        Name = name;
    }

    /// <summary>
    /// Gets the name of the database this builder configures.
    /// </summary>
    public DatabaseName Name { get; }

    /// <summary>
    /// Declares a container to be owned by this database's schema.
    /// </summary>
    /// <param name="name">The ordinal, case-sensitive container name.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The name is null, empty, or white space.</exception>
    /// <exception cref="InvalidOperationException">The name is already declared, or the configuration callback has ended.</exception>
    public BlobDatabaseBuilder AddContainer(string name)
    {
        if (_configured)
        {
            throw new InvalidOperationException(ErrorMessages.DatabaseContainerConfigurationEnded);
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!_containers.Add(name))
        {
            throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.DatabaseContainerAlreadyDeclared, Name, name));
        }
        return this;
    }

    internal IReadOnlySet<string> Configure(Action<BlobDatabaseBuilder> configure)
    {
        try
        {
            configure(this);
            return _containers;
        }
        finally
        {
            _configured = true;
        }
    }

    private sealed class DebugView
    {
        private readonly BlobDatabaseBuilder _target;

        public DebugView(BlobDatabaseBuilder target)
        {
            _target = target;
        }

        public DatabaseName Name => _target.Name;
    }
}
