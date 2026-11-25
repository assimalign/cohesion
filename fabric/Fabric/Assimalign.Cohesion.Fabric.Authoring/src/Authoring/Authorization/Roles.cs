using System.Linq;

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

    internal static string? Reserved(string name)
    {
        static string Plain(string text) => text.Replace(" ", "").Replace("-", "").ToLowerInvariant();
        return _ownNames.FirstOrDefault(predefined => Plain(predefined) == Plain(name));
    }
}
