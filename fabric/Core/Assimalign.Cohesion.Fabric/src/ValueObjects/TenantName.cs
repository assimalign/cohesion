using System;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The unique name of a tenant.
/// </summary>
/// <remarks>
/// A name is 1 to 63 lowercase ASCII letters, digits, or hyphens. It starts with a letter and does
/// not end with a hyphen.
/// </remarks>
public partial struct TenantName
{
    /// <summary>
    /// Creates a tenant name.
    /// </summary>
    /// <param name="value">The name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> is empty or white space.</exception>
    /// <exception cref="FormatException"><paramref name="value"/> does not follow the name rule.</exception>
    public TenantName(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (!NameRule.IsValid(value))
        {
            throw new FormatException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.TenantNameInvalid, value));
        }

        Value = value;
    }
}
