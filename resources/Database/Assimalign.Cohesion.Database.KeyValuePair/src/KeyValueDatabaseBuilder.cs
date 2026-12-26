using System;

using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database.KeyValuePair;

/// <summary>
/// Declares one database and its principals. Configure it through
/// <see cref="KeyValueDatabaseEngineBuilder.AddDatabase"/>.
/// </summary>
// Deviates from the interface-first rule per database-area.md. Engine builders are concrete.
[global::System.Diagnostics.DebuggerDisplay("KeyValueDatabaseBuilder {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(KeyValueDatabaseBuilder.DebugView))]
public sealed class KeyValueDatabaseBuilder
{
    private readonly DatabasePrincipalDeclarations _principals;

    internal KeyValueDatabaseBuilder(DatabasePrincipalDeclarations principals)
    {
        _principals = principals;
    }

    /// <summary>
    /// Gets the name of the declared database.
    /// </summary>
    public DatabaseName Name => _principals.Database;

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
    public KeyValueDatabaseBuilder AddPrincipal(DatabasePrincipalName name, DatabaseRole role, Action<DatabasePrincipalBuilder> configure)
    {
        _principals.Add(name, role, configure);
        return this;
    }

    private sealed class DebugView
    {
        private readonly KeyValueDatabaseBuilder _builder;

        public DebugView(KeyValueDatabaseBuilder builder) => _builder = builder;

        public DatabaseName Name => _builder.Name;
    }
}
