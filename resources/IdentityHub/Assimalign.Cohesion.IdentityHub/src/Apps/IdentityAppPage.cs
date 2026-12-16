using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.IdentityHub;

/// <summary>
/// One page of the app registrations an <see cref="IIdentityAppRegistry"/> lists.
/// </summary>
/// <remarks>
/// Only a <see langword="null"/> <see cref="Continuation"/> ends an enumeration: a page may hold
/// fewer registrations than the limit asked for, or none, and still carry one.
/// </remarks>
public sealed class IdentityAppPage
{
    /// <summary>
    /// The number of registrations a page holds when a caller does not say.
    /// </summary>
    public const int DefaultLimit = IdentityHubRecordQuery.DefaultLimit;

    /// <summary>
    /// The most registrations a page holds.
    /// </summary>
    public const int MaxLimit = IdentityHubRecordQuery.MaxLimit;

    /// <summary>
    /// Initializes a page.
    /// </summary>
    /// <param name="apps">The page's registrations. The list is copied.</param>
    /// <param name="continuation">
    /// The token that continues the enumeration after this page, or <see langword="null"/> when
    /// this is the last page.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="apps"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="apps"/> holds a <see langword="null"/> registration, or
    /// <paramref name="continuation"/> is empty.
    /// </exception>
    public IdentityAppPage(IEnumerable<IdentityApp> apps, string? continuation)
    {
        ArgumentNullException.ThrowIfNull(apps);
        if (continuation is { Length: 0 })
        {
            throw new ArgumentException(ErrorMessages.PageContinuationEmpty, nameof(continuation));
        }

        var snapshot = new List<IdentityApp>();
        foreach (IdentityApp app in apps)
        {
            if (app is null)
            {
                throw new ArgumentException(ErrorMessages.PageAppRequired, nameof(apps));
            }

            snapshot.Add(app);
        }

        Apps = Array.AsReadOnly(snapshot.ToArray());
        Continuation = continuation;
    }

    /// <summary>
    /// Gets the page's registrations.
    /// </summary>
    public IReadOnlyList<IdentityApp> Apps { get; }

    /// <summary>
    /// Gets the token that continues the enumeration after this page, or <see langword="null"/>
    /// when this is the last page.
    /// </summary>
    public string? Continuation { get; }
}
