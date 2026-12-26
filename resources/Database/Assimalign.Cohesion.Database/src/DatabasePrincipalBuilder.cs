using System;
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;

using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database;

/// <summary>
/// Declares one principal of a database: a name, a role and the outside identity it stands for.
/// </summary>
/// <remarks>
/// The <c>AddPrincipal</c> method of each model's database builder creates it for its callback, and
/// the callback chooses exactly one origin.
/// </remarks>
// Deviates from the interface-first rule per database-area.md. Database builders are concrete.
[DebuggerDisplay("DatabasePrincipalBuilder {Name,nq} ({Role})")]
public sealed class DatabasePrincipalBuilder
{
    // With the longest name, issuer and subject a stored principal still fits one page.
    private const int maximumOriginLength = 1024;

    /// <summary>
    /// Initializes the declaration of one principal without an origin.
    /// </summary>
    /// <param name="name">The name of the principal in its database.</param>
    /// <param name="role">The role of the principal in its database.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is the default value.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="role"/> is <see cref="DatabaseRole.None"/> or not a defined role.
    /// </exception>
    public DatabasePrincipalBuilder(DatabasePrincipalName name, DatabaseRole role)
    {
        if (!DatabasePrincipalName.IsValid(name.Value, out string? message))
        {
            throw new ArgumentException(message, nameof(name));
        }
        if (role == DatabaseRole.None || !Enum.IsDefined(role))
        {
            throw new ArgumentOutOfRangeException(nameof(role));
        }

        Name = name;
        Role = role;
    }

    /// <summary>
    /// Gets the name of the principal in its database.
    /// </summary>
    public DatabasePrincipalName Name { get; }

    /// <summary>
    /// Gets the role of the principal in its database.
    /// </summary>
    public DatabaseRole Role { get; }

    /// <summary>
    /// Gets the issuer of the outside identity, or null before an origin is chosen.
    /// </summary>
    public string? Issuer { get; private set; }

    /// <summary>
    /// Gets the subject the principal stands for, or null when it stands for a group or has no
    /// origin yet.
    /// </summary>
    public string? Subject { get; private set; }

    /// <summary>
    /// Gets the group the principal stands for, or null when it stands for a subject or has no
    /// origin yet.
    /// </summary>
    public string? Group { get; private set; }

    /// <summary>
    /// Makes the principal stand for one subject of an outside issuer.
    /// </summary>
    /// <param name="issuer">
    /// The issuer, compared exactly with the <see cref="Claim.Issuer"/> of the caller's subject claim.
    /// </param>
    /// <param name="subject">
    /// The subject, compared exactly with the caller's claim <c>sub</c>, or with its
    /// <see cref="ClaimTypes.NameIdentifier"/> claim when it has no <c>sub</c>.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A text is null, blank, longer than 1,024 characters or invalid UTF-16.
    /// </exception>
    /// <exception cref="InvalidOperationException">The principal already has an origin.</exception>
    public DatabasePrincipalBuilder FromExternal(string issuer, string subject)
    {
        ThrowIfInvalid(issuer, nameof(issuer));
        ThrowIfInvalid(subject, nameof(subject));
        ThrowIfChosen();
        Issuer = issuer;
        Subject = subject;
        return this;
    }

    /// <summary>
    /// Makes the principal stand for every member of a group of an outside issuer.
    /// </summary>
    /// <param name="issuer">
    /// The issuer, compared exactly with the <see cref="Claim.Issuer"/> of the caller's group claim.
    /// </param>
    /// <param name="group">
    /// The group, compared exactly with the caller's <c>groups</c> and
    /// <see cref="ClaimTypes.GroupSid"/> claims.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A text is null, blank, longer than 1,024 characters or invalid UTF-16.
    /// </exception>
    /// <exception cref="InvalidOperationException">The principal already has an origin.</exception>
    public DatabasePrincipalBuilder FromExternalGroup(string issuer, string group)
    {
        ThrowIfInvalid(issuer, nameof(issuer));
        ThrowIfInvalid(group, nameof(group));
        ThrowIfChosen();
        Issuer = issuer;
        Group = group;
        return this;
    }

    private void ThrowIfInvalid(string text, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text, parameter);
        if (text.Length > maximumOriginLength || !Utf16Text.IsValid(text))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PrincipalOriginTextInvalid,
                parameter, Name, maximumOriginLength), parameter);
        }
    }

    private void ThrowIfChosen()
    {
        if (Issuer is not null)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PrincipalOriginRepeated, Name));
        }
    }
}
