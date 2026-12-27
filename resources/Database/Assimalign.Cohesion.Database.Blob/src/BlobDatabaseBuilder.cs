using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database.Blob;

/// <summary>
/// Declares the principals and the named containers the engine provisions for one Blob database.
/// </summary>
[DebuggerDisplay("BlobDatabaseBuilder {Name,nq}")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class BlobDatabaseBuilder
{
    private readonly HashSet<string> _containers = new(StringComparer.Ordinal);
    private readonly DatabasePrincipalDeclarations _principals;
    private readonly Action<BlobDatabaseBuilder>? _configure;
    private bool _configured;

    internal BlobDatabaseBuilder(DatabaseName name, Action<BlobDatabaseBuilder>? configure)
    {
        Name = name;
        _configure = configure;
        _principals = new DatabasePrincipalDeclarations(name, EnsureMutable);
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
        EnsureMutable();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!_containers.Add(name))
        {
            throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.DatabaseContainerAlreadyDeclared, Name, name));
        }
        return this;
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
    /// The configuration callback has ended, <paramref name="configure"/> chose neither a subject nor a group, or
    /// the database already declares a principal with the same name, subject or group.
    /// </exception>
    public BlobDatabaseBuilder AddPrincipal(DatabasePrincipalName name, DatabaseRole role, Action<DatabasePrincipalBuilder> configure)
    {
        _principals.Add(name, role, configure);
        return this;
    }

    internal IReadOnlySet<string> Containers => _containers;

    internal IReadOnlyList<DatabasePrincipalBuilder> Principals => _principals.Principals;

    internal void Configure()
    {
        try
        {
            _configure?.Invoke(this);
        }
        finally
        {
            _configured = true;
        }
    }

    private void EnsureMutable()
    {
        if (_configured)
        {
            throw new InvalidOperationException(ErrorMessages.DatabaseConfigurationEnded);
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
