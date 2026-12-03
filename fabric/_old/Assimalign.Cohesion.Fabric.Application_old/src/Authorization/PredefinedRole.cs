using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies a role supplied by the ResourceManager or a provider.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API uses a distinct predefined role as the base of a custom role.
public sealed class PredefinedRole : Role
{
    private static readonly string[] _reservedNames =
    [
        "Owner", "Contributor", "Application Deployer", "Reader", "Diagnostics Reader", "Operator",
        "Incident Responder", "Access Administrator", "Deny Administrator", "What-If Reader",
    ];

    private PredefinedRole(string name, string? area) : base(name)
    {
        Area = area;
    }

    /// <summary>
    /// Gets the area the role applies to, if limited to one area.
    /// </summary>
    internal string? Area { get; }

    internal override IReadOnlyList<string> Areas => Area is null ? [] : [Area];

    /// <summary>Gets the predefined Owner role.</summary>
    public static PredefinedRole Owner => Create(null, "Owner");

    /// <summary>Gets the predefined Contributor role.</summary>
    public static PredefinedRole Contributor => Create(null, "Contributor");

    /// <summary>Gets the predefined Reader role.</summary>
    public static PredefinedRole Reader => Create(null, "Reader");

    /// <summary>Gets the predefined Operator role for reading and operating resources in scope.</summary>
    public static PredefinedRole Operator => Create(null, "Operator");

    /// <summary>
    /// Creates a predefined role, prefixing its name with the provider area when supplied.
    /// </summary>
    /// <param name="area">The provider area, or <see langword="null"/> for ResourceManager roles.</param>
    /// <param name="name">The role name within the area.</param>
    /// <returns>The predefined role.</returns>
    public static PredefinedRole Create(string? area, string name)
        => new(area is null ? name : $"{area} {name}", area);

    /// <summary>Validates that the name is available for a custom role.</summary>
    /// <param name="name">The proposed role name.</param>
    /// <exception cref="ArgumentException">The name is reserved for a predefined role.</exception>
    internal static void CheckName(string name)
    {
        static string Plain(string text) => text.Replace(" ", "").Replace("-", "").ToLowerInvariant();
        var plainName = Plain(name);
        if (_reservedNames.FirstOrDefault(predefined => Plain(predefined) == plainName) is { } predefined)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ReservedRoleName, name, predefined));
        }
    }
}
