using System;
using System.Globalization;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authorization.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies the user or group receiving a role assignment.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring contract uses a concrete record for this value.
public sealed record Principal
{
    private Principal(string kind, string name)
    {
        Kind = kind;
        Name = name;
    }

    /// <summary>
    /// Gets the principal category.
    /// </summary>
    public string Kind { get; }
    /// <summary>
    /// Gets the name of the principal.
    /// </summary>
    public string Name { get; }
    /// <summary>
    /// Identifies a group by name.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <returns>A principal identifying the group.</returns>
    /// <exception cref="ArgumentException">The supplied name is empty.</exception>
    public static Principal Group(string name) => new("group", RequireName(name, "A group's name"));
    /// <summary>
    /// Identifies a user by name.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <returns>A principal identifying the user.</returns>
    /// <exception cref="ArgumentException">The supplied name is empty.</exception>
    public static Principal User(string name) => new("user", RequireName(name, "A user's name"));

    private static string RequireName(string name, string what)
        => string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.MissingDeclarationName, what))
            : name;
}
