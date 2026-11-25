using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authoring.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides common resource declaration behavior and access controls.
/// </summary>
public abstract class ResourceDeclaration : PlatformBlockHolder
{
    private readonly List<IFabricApplicationBuilder> _waitingIn = new();
    private string? _declaredAs;
    private ResourceLock? _resourceLock;
    private RoleAssignment[] _roleAssignments = [];

    /// <summary>
    /// Sets the resource lock.
    /// </summary>
    /// <exception cref="ArgumentException">The lock is invalid.</exception>
    /// <exception cref="InvalidOperationException">The member is already written or the declaration is closed.</exception>
    public ResourceLock Lock
    {
        set
        {
            Wrote();
            _resourceLock = value is ResourceLock.CannotDelete or ResourceLock.ReadOnly
                ? value
                : throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.InvalidResourceLock, (int)value));
        }
    }

    /// <summary>
    /// Sets the role assignments scoped to the resource.
    /// </summary>
    /// <exception cref="ArgumentException">The list or one of its items is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already written or the declaration is closed.</exception>
    /// <exception cref="NotSupportedException">The getter is called.</exception>
    public DeclarationList<RoleAssignment> RoleAssignments
    {
        [Obsolete(Written.List, true)] get => throw Written.Never();
        set
        {
            Wrote();
            _roleAssignments = Declared.List(value, "RoleAssignments");
        }
    }

    private protected virtual string[] BindNames => [];


    /// <summary>
    /// Reports the resource-specific declarations to the builder.
    /// </summary>
    /// <param name="context">The context receiving the declaration.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected virtual void OnDeclare(DeclarationContext context)
    {
    }

    /// <summary>
    /// Records that this declaration refers to a resource.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="resource">The resource referenced by the declaration.</param>
    /// <param name="member">The name of the declaration member.</param>
    /// <returns>The referenced resource.</returns>
    /// <exception cref="ArgumentException">The referenced resource is null.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected T Points<T>(T? resource, string member) where T : class
    {
        var known = Declared.NotNull(resource, member);
        NamesResource((known as Resource)?.Identity);
        return known;
    }

    /// <summary>
    /// Tracks this declaration until it is registered with its resource’s application.
    /// </summary>
    /// <param name="identity">The identity of the resource.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected void NamesResource(ResourceIdentity? identity)
    {
        if (identity is not null && _declaredAs is null && !_waitingIn.Contains(identity.Owner))
        {
            identity.Owner.Wait(this, identity.Name.Value);
            _waitingIn.Add(identity.Owner);
        }
    }

    /// <summary>Gets the declaration type name for diagnostics.</summary>
    /// <returns>The unqualified type name.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string GetDeclarationTypeName()
    {
        // Use the base diagnostic representation so overrides cannot change the reported type name.
        var qualifiedName = base.ToString()!;
        var genericArguments = qualifiedName.IndexOf('[');
        var typeName = genericArguments < 0 ? qualifiedName.AsSpan() : qualifiedName.AsSpan(0, genericArguments);
        return typeName[(typeName.LastIndexOfAny('.', '+') + 1)..].ToString();
    }

    /// <summary>Removes this object from the pending declarations when an Add verb receives it.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Arrived()
    {
        _waitingIn.ForEach(builder => builder.Arrived(this));
        _waitingIn.Clear();
    }

    /// <summary>Applies the declaration to its resource and seals it.</summary>
    /// <param name="context">The context receiving the declaration.</param>
    /// <exception cref="InvalidOperationException">The declaration was already used or contains a conflict.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Declare(DeclarationContext context)
    {
        if (_declaredAs is not null)
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DeclarationObjectReused, _declaredAs, context.Identity.Name));
        }
        OnDeclare(context);
        context.Blocks(this);
        context.Access(_resourceLock, _roleAssignments, BindNames);
        _declaredAs = context.Identity.Name.Value;
        SealBlocks(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ClosedDeclaration, _declaredAs));
        context.Identity.Ports = context.Ports;
    }
}
