using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Internal;

/// <summary>
/// A role definition resource and the rules its permissions must meet.
/// </summary>
public sealed partial class IdentityRoleDefinitionResourceDefinition : ResourceDefinition<IdentityRoleDefinitionResource>
{
    /// <summary>
    /// Creates a definition for a role definition resource and the resources it must be applied after.
    /// </summary>
    /// <param name="resource">The role definition's desired state.</param>
    /// <param name="dependsOn">The IDs of resources in the same model that must be applied first.</param>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> or <paramref name="dependsOn"/> is <see langword="null"/>.</exception>
    public IdentityRoleDefinitionResourceDefinition(IdentityRoleDefinitionResource resource, IReadOnlyList<ResourceId> dependsOn) : base(resource, dependsOn)
    {
    }

    /// <summary>
    /// Reports an error for each permission whose value is not "{namespace}/{type}/{operation}", where the
    /// operation is "read", "write", "deploy" or "actions/{verb}".
    /// </summary>
    /// <param name="context">The validation context.</param>
    /// <param name="cancellationToken">A token that cancels validation.</param>
    /// <returns>A task that completes when validation finishes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var permissions = Resource.Properties.Permissions;
        for (var index = 0; index < permissions.Count; index++)
        {
            var value = permissions[index]?.Value;
            if (value is null || !PermissionPattern().IsMatch(value))
            {
                context.AddDiagnostic(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, "IdentityPermissionInvalid",
                    string.Format(CultureInfo.CurrentCulture, IdentityErrorMessages.IdentityPermissionInvalid, value), $"permissions[{index}].value"));
            }
        }
        return ValueTask.CompletedTask;
    }

    [GeneratedRegex(@"^[^/\s]+/[^/\s]+/(read|write|deploy|actions/[^/\s]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex PermissionPattern();
}
