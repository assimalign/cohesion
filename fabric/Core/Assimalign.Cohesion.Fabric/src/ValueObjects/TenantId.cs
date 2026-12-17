﻿using System;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies a tenant by its unique name.
/// </summary>
/// <remarks>
/// <para>The string form is:</para>
/// <code>
/// tenants/{tenant}
/// </code>
/// </remarks>
public partial struct TenantId
{
    private const string tenantsSegment = "tenants";

    internal static TenantId ParsePath(string value) => new(value);

    private TenantId(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var parts = value.Split('/');
        if (parts.Length != 2 || !string.Equals(parts[0], tenantsSegment, StringComparison.Ordinal) || !NameRule.IsValid(parts[1]))
        {
            throw new FormatException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.TenantIdInvalid, value));
        }

        Value = value;
    }

    /// <summary>
    /// Creates the ID of a tenant from its name.
    /// </summary>
    /// <param name="name">The tenant's unique name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> has no value.</exception>
    public TenantId(TenantName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Value = $"{tenantsSegment}/{name.Value}";
    }

    /// <summary>
    /// Gets the tenant's name. A default tenant ID has a default name.
    /// </summary>
    public TenantName Name => Value is null ? default : new TenantName(Value[(tenantsSegment.Length + 1)..]);
}
