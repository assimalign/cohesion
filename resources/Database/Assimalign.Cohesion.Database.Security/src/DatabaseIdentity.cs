using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Security;

/// <summary>
/// Who a caller is, as a <see cref="DatabaseAuthenticator"/> proved it.
/// </summary>
/// <remarks>
/// <see cref="Issuer"/> and <see cref="Subject"/> together name one caller. <see cref="Name"/> is
/// for people to read and proves nothing.
/// </remarks>
public sealed class DatabaseIdentity
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseIdentity"/> class.
    /// </summary>
    /// <param name="subject">The name of the caller at its issuer.</param>
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="subject"/> is blank.</exception>
    public DatabaseIdentity(string subject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        Subject = subject;
    }

    /// <summary>
    /// Gets the name of the caller at its issuer. It stays the same as long as the caller does.
    /// </summary>
    public string Subject { get; }

    /// <summary>
    /// Gets who vouches for the caller, such as the address of an identity provider, or null when
    /// nobody outside the database does.
    /// </summary>
    /// <exception cref="ArgumentException">The value is blank.</exception>
    public string? Issuer
    {
        get;
        init
        {
            if (value is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(value);
            }

            field = value;
        }
    }

    /// <summary>
    /// Gets the name to show for the caller. It is the <see cref="Subject"/> unless it is set.
    /// </summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    /// <exception cref="ArgumentException">The value is blank.</exception>
    public string Name
    {
        get => field ?? Subject;
        init
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            field = value;
        }
    }

    /// <summary>
    /// Gets the groups at the issuer that the caller belongs to. The list is a copy of the one that
    /// was set, and it is empty unless one was.
    /// </summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    public IReadOnlyList<string> Groups
    {
        get;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            field = [.. value];
        }
    } = [];
}
