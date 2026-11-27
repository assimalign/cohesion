using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Adds binding grants to declarations of resources other applications can reference.
/// </summary>
public abstract class BindableDeclaration : ResourceDeclaration
{
    private string[] _allowBind = [];

    /// <summary>
    /// Sets the names of the applications that may reference this resource.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The list or one of its items is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already written or the declaration is closed.</exception>
    public DeclarationList<string> AllowBind
    {
        set
        {
            Wrote();
            _allowBind = FabricDeclarationException.ThrowIfInvalidList(value, "AllowBind");
        }
    }

    private protected override string[] BindNames => _allowBind;
}
