using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Internal;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Represents an application role that role assignments can grant.
/// </summary>
public sealed partial class IdentityRoleDefinitionResource : Resource<IdentityRoleDefinitionResourceProperties>
{
    /// <summary>
    /// Creates a role definition resource.
    /// </summary>
    /// <param name="name">The role name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public IdentityRoleDefinitionResource(ResourceName name) : base(name, ResourceCategory.IdentityRoleDefinition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Properties = new IdentityRoleDefinitionResourceProperties(this);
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
        var permissions = Properties!.Permissions;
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


    /// <inheritdoc />
    protected override bool RequiresApplicationForDerivedState => true;

    /// <inheritdoc />
    protected override void OnPropertiesUpdated(ResourceAddress address)
        => Properties!.AssignRoleId(address);

    [GeneratedRegex(@"^[^/\s]+/[^/\s]+/(read|write|deploy|actions/[^/\s]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex PermissionPattern();
}
