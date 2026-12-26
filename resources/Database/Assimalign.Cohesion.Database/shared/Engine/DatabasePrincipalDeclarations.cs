using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Security;

// Deviates from namespace-matches-assembly: this model-local helper is compiled
// from the Database root's shared source into each model assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// The principals that a model's database builder declares for its database.
/// </summary>
/// <remarks>
/// A builder that has chosen refuses every further choice, so it is the declaration itself.
/// </remarks>
internal sealed class DatabasePrincipalDeclarations
{
    private readonly Action _ensureMutable;
    private readonly List<DatabasePrincipalBuilder> _principals = [];

    internal DatabasePrincipalDeclarations(DatabaseName database, Action ensureMutable)
    {
        Database = database;
        _ensureMutable = ensureMutable;
    }

    internal DatabaseName Database { get; }

    internal IReadOnlyList<DatabasePrincipalBuilder> Principals => _principals;

    /// <summary>
    /// Declares one principal. A callback that throws declares nothing.
    /// </summary>
    /// <exception cref="ArgumentException">The name is the default value.</exception>
    /// <exception cref="ArgumentNullException">The callback is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The role is none or not defined.</exception>
    /// <exception cref="InvalidOperationException">
    /// The builder is frozen, the callback chose neither an origin nor a password, or another
    /// principal of the database has the name or the origin.
    /// </exception>
    internal void Add(DatabasePrincipalName name, DatabaseRole role, Action<DatabasePrincipalBuilder> configure)
    {
        _ensureMutable();
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new DatabasePrincipalBuilder(name, role);
        configure(builder);
        var origin = DatabasePrincipalOrigin.Find(builder);
        if (origin is null && builder.Password is null)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                EngineErrorMessages.PrincipalWithoutOrigin, Database, name));
        }

        // Checked after the callback, because it can declare principals too.
        foreach (var declared in _principals)
        {
            if (declared.Name == name)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    EngineErrorMessages.PrincipalAlreadyDeclared, Database, declared.Name));
            }

            // A role belongs to an origin. Two principals of one origin could give it two roles.
            if (origin is not null && DatabasePrincipalOrigin.Find(declared) == origin)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    EngineErrorMessages.PrincipalOriginAlreadyDeclared, Database, declared.Name, name));
            }
        }

        _principals.Add(builder);
    }
}
