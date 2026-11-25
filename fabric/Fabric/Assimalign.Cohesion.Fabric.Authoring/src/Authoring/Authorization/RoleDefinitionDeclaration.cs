using System;
using System.Globalization;
using System.Linq;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authoring.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Specifies the description, base role and permissions of a custom role.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class RoleDefinitionDeclaration : CallbackOptions
{
    private PredefinedRole? _basedOn;
    private Permission[] _permissions = [];
    private string _description = string.Empty;

    /// <summary>
    /// Creates a declaration to be populated with a description and role grants.
    /// </summary>
    public RoleDefinitionDeclaration()
    {
    }

    /// <summary>
    /// Sets the purpose of the role.
    /// </summary>
    /// <exception cref="ArgumentException">The description is null, blank or contains reference text.</exception>
    /// <exception cref="InvalidOperationException">The member is already written or the declaration is closed.</exception>
    public required string Description
    {
        set
        {
            Wrote();
            if (string.IsNullOrWhiteSpace(Declared.Literal(Declared.NotNull(value, "Description"))))
            {
                throw new ArgumentException(ErrorMessages.RoleDescriptionEmpty);
            }
            _description = value;
        }
    }

    /// <summary>
    /// Sets the predefined base role.
    /// </summary>
    /// <exception cref="ArgumentException">The base role is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already written or the declaration is closed.</exception>
    public PredefinedRole BasedOn
    {
        set
        {
            Wrote();
            _basedOn = Declared.NotNull(value, "BasedOn");
        }
    }

    /// <summary>
    /// Sets the catalog permissions added by the role.
    /// </summary>
    /// <exception cref="ArgumentException">The list contains null or duplicate permissions, or the list is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already written or the declaration is closed.</exception>
    /// <exception cref="NotSupportedException">The getter is called.</exception>
    public DeclarationList<Permission> Permissions
    {
        [Obsolete(Written.List, true)] get => throw Written.Never();
        set
        {
            Wrote();
            _permissions = Declared.List(value, "Permissions");

            if (_permissions.GroupBy(permission => permission.Name).FirstOrDefault(group => group.Count() > 1)
                is { Key: var twice })
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateRolePermission, twice));
            }
        }
    }

    internal CustomRole Define(object ownerToken, string ownerName, string name)
        => _basedOn is null && _permissions.Length == 0
            ? throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EmptyRoleDefinition, name))
            : new(ownerToken, ownerName, name, _description, _basedOn, _permissions);
}
