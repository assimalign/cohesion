﻿using System;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies an application by its tenant and its name, which is unique within the tenant.
/// </summary>
/// <remarks>
/// <para>The string form is:</para>
/// <code>
/// tenants/{tenant}/applications/{application}
/// </code>
/// </remarks>
public partial struct ApplicationId
{
    private const string applicationsSegment = "applications";

    internal static ApplicationId ParsePath(string value) => new(value);

    private ApplicationId(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var parts = value.Split('/');
        if (parts.Length != 4 || !string.Equals(parts[0], "tenants", StringComparison.Ordinal) || !NameRule.IsValid(parts[1]) ||
            !string.Equals(parts[2], applicationsSegment, StringComparison.Ordinal) || !NameRule.IsValid(parts[3]))
        {
            throw new FormatException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ApplicationIdInvalid, value));
        }

        Value = value;
    }

    /// <summary>
    /// Creates the ID of an application from its tenant and name.
    /// </summary>
    /// <param name="tenant">The tenant that owns the application.</param>
    /// <param name="name">The application's name, unique within the tenant.</param>
    /// <exception cref="ArgumentException"><paramref name="tenant"/> or <paramref name="name"/> has no value.</exception>
    public ApplicationId(TenantId tenant, ApplicationName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant.Value, nameof(tenant));
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Value = $"{tenant.Value}/{applicationsSegment}/{name.Value}";
    }

    /// <summary>
    /// Gets the tenant that owns the application. A default application ID has a default tenant.
    /// </summary>
    public TenantId Tenant => Value is null ? default : new TenantId(new TenantName(Value.Split('/')[1]));

    /// <summary>
    /// Gets the application's name. A default application ID has a default name.
    /// </summary>
    public ApplicationName Name => Value is null ? default : new ApplicationName(Value[(Value.LastIndexOf('/') + 1)..]);
}
