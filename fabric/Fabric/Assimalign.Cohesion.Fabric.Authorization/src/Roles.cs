using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authorization.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Exposes predefined application roles and hosts provider role groups.
/// </summary>
public static class Roles
{
    private static readonly string[] _ownNames =
    [
        "Owner", "Contributor", "Application Deployer", "Reader", "Diagnostics Reader", "Operator",
        "Incident Responder", "Access Administrator", "Deny Administrator", "What-If Reader",
    ];

    /// <summary>
    /// Gets the predefined Owner role.
    /// </summary>
    public static PredefinedRole Owner => Own.Role("Owner");
    /// <summary>
    /// Gets the predefined Contributor role.
    /// </summary>
    public static PredefinedRole Contributor => Own.Role("Contributor");
    /// <summary>
    /// Gets the predefined Reader role.
    /// </summary>
    public static PredefinedRole Reader => Own.Role("Reader");

    /// <summary>
    /// Gets the predefined Operator role for reading and operating resources in scope.
    /// </summary>
    public static PredefinedRole Operator => Own.Role("Operator");

    private sealed class Own : PredefinedRole.Group
    {
        private Own() : base(null)
        {
        }

        internal static PredefinedRole Role(string name) => new Own().Define(name);
    }

    /// <summary>Validates that the name is available for a custom role.</summary>
    /// <param name="name">The proposed role name.</param>
    /// <exception cref="ArgumentException">The name is reserved for a predefined role.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void CheckName(string name)
    {
        static string Plain(string text) => text.Replace(" ", "").Replace("-", "").ToLowerInvariant();
        var plainName = Plain(name);
        if (_ownNames.FirstOrDefault(predefined => Plain(predefined) == plainName) is { } predefined)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ReservedRoleName, name, predefined));
        }
    }
}
