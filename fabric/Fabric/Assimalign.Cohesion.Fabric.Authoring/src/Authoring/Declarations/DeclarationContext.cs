using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authoring.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Lets packages validate and record a resource declaration as its verb runs.
/// </summary>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class DeclarationContext
{
    private readonly IFabricApplicationBuilder _app;
    private readonly IResourceDeclarationDefaults? _defaults;
    private readonly List<string> _facts = new();
    private readonly Dictionary<string, string[]> _remembered = new();
    private Func<DeclarationContext, string?>? _complete;
    private string? _kind;

    /// <summary>Creates a context that records facts and references for a resource declaration.</summary>
    /// <param name="app">The owning application builder.</param>
    /// <param name="identity">The identity of the resource being declared.</param>
    /// <param name="defaults">The resource-type declaration hook, if any.</param>
    /// <param name="runsPrivileged">Whether the scope supports elevated requirements.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public DeclarationContext(IFabricApplicationBuilder app, ResourceIdentity identity,
        IResourceDeclarationDefaults? defaults, bool runsPrivileged = false)
    {
        _app = app;
        Identity = identity;
        _defaults = defaults;
        defaults?.Configure(this, runsPrivileged);
    }

    /// <summary>
    /// Gets the identity of the resource being declared.
    /// </summary>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ResourceIdentity Identity { get; }

    /// <summary>
    /// Creates a refusal that names the resource.
    /// </summary>
    /// <param name="message">The reason the declaration is refused.</param>
    /// <returns>The exception describing the refusal.</returns>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public InvalidOperationException Refuse(string message) => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourceDeclarationRefusal, Identity.Name, message));

    /// <summary>
    /// Formats the rule when the declaration applies to the in-process platform.
    /// </summary>
    /// <param name="rule">The in-process rule to report.</param>
    /// <returns>The formatted platform rule, or an empty string when it does not apply.</returns>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string InProcessRule(string rule)
        => _app.TargetPlatforms.Any(platform => platform.Name == "inprocess")
            && Identity.OnlyOn is not { Name: not "inprocess" }
                ? $"; in process {rule} (platform rule)"
                : "";

    /// <summary>
    /// Validates that the referenced resource is available to this declaration.
    /// </summary>
    /// <param name="resource">The resource referenced by the declaration.</param>
    /// <exception cref="InvalidOperationException">The target is from another builder or is unavailable on a target platform.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Reference(Resource? resource) => Reference(resource?.Identity);

    /// <summary>
    /// Validates that the referenced resource is available to this declaration.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="value">The portable value whose source is being referenced.</param>
    /// <exception cref="InvalidOperationException">The target is from another builder or is unavailable on a target platform.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Reference<T>(PortableValue<T>? value) where T : notnull => Reference(value?.Source);

    /// <summary>
    /// Validates that the referenced resource is available to this declaration.
    /// </summary>
    /// <param name="target">The resource identity being referenced.</param>
    /// <exception cref="InvalidOperationException">The target is from another builder or is unavailable on a target platform.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Reference(ResourceIdentity? target)
    {
        if (Mine(target) is { OnlyOn: { } platform } && Identity.OnlyOn != platform)
        {
            throw Refuse(Identity.OnlyOn is null
            ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.PortableResourcePlatformReference, target!.Name, platform, platform.Word)
            : string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourcePlatformReferenceMismatch, target!.Name, platform, Identity.OnlyOn, Identity.OnlyOn.Word));
        }
    }

    /// <summary>
    /// Validates a resource reference made from a platform block.
    /// </summary>
    /// <param name="target">The resource identity being referenced.</param>
    /// <param name="site">The platform and location of the block.</param>
    /// <param name="member">The name of the declaration member.</param>
    /// <exception cref="InvalidOperationException">The target is from another builder or is unavailable on the block’s platform.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void ReferenceFromBlock(ResourceIdentity? target, BlockSite site, string member)
    {
        if (Mine(target) is { OnlyOn: { } platform } && platform != site.Platform)
        {
            throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PlatformBlockReferenceMismatch, member, site.Platform.Word, target!.Name, platform, site.Platform, target.Name));
        }
    }

    private ResourceIdentity? Mine(ResourceIdentity? target)
    {
        if (target is not null && !ReferenceEquals(target.Owner, _app))
        {
            throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ForeignBuilderResource, target.Name, target.Owner.Name, _app.Name));
        }
        return target;
    }

    /// <summary>
    /// Validates that the subject belongs to the current application and is available on the target platforms.
    /// </summary>
    /// <param name="subject">The resource the declaration acts on.</param>
    /// <param name="member">The name of the declaration member.</param>
    /// <exception cref="InvalidOperationException">The subject is external to the application or unavailable on a target platform.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Subject(Resource subject, string member)
    {
        Reference(subject);
        if (subject.Identity.Application is { } owner)
        {
            throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ExternalResourceSubject, member, subject.Name, owner));
        }
    }

    /// <summary>
    /// Reserves a key for a single resource in the application.
    /// </summary>
    /// <param name="key">The key for the entry.</param>
    /// <param name="refuse">A function that describes the conflict using the first resource name.</param>
    /// <exception cref="InvalidOperationException">A resource already claimed the key.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Once(string key, Func<string, string> refuse)
    {
        if (Claim(key, Identity.Name.Value) is { } holder)
        {
            throw Refuse(refuse(holder));
        }
    }

    /// <summary>Reserves a key under the supplied holder.</summary>
    /// <param name="key">The key to reserve.</param>
    /// <param name="holder">The holder to record for a new claim.</param>
    /// <returns>The previous holder, or null if this call reserved the key.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string? Claim(string key, string holder) => _app.Claim(key, holder);

    /// <summary>
    /// Attaches a value to the identity of the current resource.
    /// </summary>
    /// <param name="key">The key for the entry.</param>
    /// <param name="value">The portable value whose source is being referenced.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Tag(string key, string value) => Identity.SetTag(key, value);

    /// <summary>
    /// Records names for use by platform blocks.
    /// </summary>
    /// <param name="kind">The category used to store the names.</param>
    /// <param name="names">The names to record.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Remember(string kind, IEnumerable<string> names) => _remembered[kind] = [.. names];

    /// <summary>
    /// Gets the names recorded for the specified category.
    /// </summary>
    /// <param name="kind">The category used to store the names.</param>
    /// <returns>The recorded names, or null when the category is absent.</returns>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public IReadOnlyList<string>? Remembered(string kind) => _remembered.GetValueOrDefault(kind);

    /// <summary>
    /// Checks setting key uniqueness and the availability of resources referenced by settings.
    /// </summary>
    /// <param name="settings">The settings assigned to the declaration, if any.</param>
    /// <exception cref="InvalidOperationException">Two keys normalize to the same key, or a referenced resource is unavailable.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void ReportSettings(Settings? settings)
    {
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in settings?.Entries() ?? [])
        {
            if (!keys.TryAdd(key.Replace("__", ":"), key))
            {
                throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateNormalizedSetting, keys[key.Replace("__", ":")], key));
            }
            Reference(value.Source);
        }
    }

    /// <summary>
    /// Validates and applies the platform blocks attached at this site.
    /// </summary>
    /// <param name="holder">The object holding the attached blocks, if supplied.</param>
    /// <param name="prefix">The prefix for the reported value.</param>
    /// <param name="data">The declaration-specific data for this site, if supplied.</param>
    /// <exception cref="InvalidOperationException">A block targets an unavailable platform or refuses the declaration.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Blocks(PlatformBlockHolder? holder, string prefix = "", object? data = null)
    {
        foreach (var (platform, block) in holder?.Blocks() ?? [])
        {
            var word = platform.Word;
            if (!_app.TargetPlatforms.Contains(platform))
            {
                throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.UntargetedPlatformBlock, word, _app.Name, platform));
            }
            if (Identity.OnlyOn is { } only && only != platform)
            {
                throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.UnusedPlatformBlock, only, word));
            }
            block.Declare(this, new(platform, data ?? _defaults, prefix + word + " block"));
            _facts.Add($"{prefix}{word} block");
        }
    }

    internal void Access(ResourceLock? resourceLock, RoleAssignment[] roles, string[] allowBind)
    {
        var area = Names.Area(Identity.Type);
        for (var index = 0; index < roles.Length; index++)
        {
            var role = roles[index].Role;
            _app.Authorization.Mine(role);
            if (role is CustomRole custom && !custom.Covers(area))
            {
                throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CustomRoleAreaMismatch, role.Name, Identity.Type, string.Join(" and ", custom.Reach), string.Join(" or ", custom.Reach)));
            }
            if (!role.Covers(area))
            {
                throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RoleAreaMismatch, role.Name, role.Areas[0], Identity.Type, area));
            }
            if (role is CustomRole typed && !typed.Grants(Identity.Type))
            {
                var types = typed.TypesOf(area);
                throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CustomRoleTypeMismatch, role.Name, Identity.Type, area, string.Join(" and ", types), string.Join(" or ", types)));
            }
            if (roles.Take(index).Any(roles[index].Same))
            {
                throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateResourceRoleAssignment, role.Name, roles[index].Principal.Kind, roles[index].Principal.Name));
            }
        }
        for (var index = 0; index < allowBind.Length; index++)
        {
            var name = Names.Check(allowBind[index], "an application name in AllowBind");
            if (name == _app.Name)
            {
                throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.AllowBindSelfGrant, name));
            }
            if (allowBind.Take(index).Contains(name))
            {
                throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateAllowBindGrant, name));
            }
        }
        if (resourceLock is not null)
        {
            _facts.Add($"lock {resourceLock}");
        }

        if (roles.Length > 0)
        {
            _facts.Add($"role assignments: {roles.Length}");
        }

        if (allowBind.Length > 0)
        {
            _facts.Add($"AllowBind {string.Join(", ", allowBind)}");
        }
    }

    /// <summary>
    /// Adds a detail to the printed declaration.
    /// </summary>
    /// <param name="fact">The text to include in the resource description.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Fact(string fact) => _facts.Add(fact);

    /// <summary>Sets the hook that finalizes the kind-specific declaration.</summary>
    /// <param name="complete">The hook that validates the completed declaration and returns its description label.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void CompleteWith(Func<DeclarationContext, string?> complete) => _complete = complete;

    internal void Complete()
    {
        _kind = _complete?.Invoke(this);
        _complete = null;
    }

    /// <summary>Formats the facts recorded by this declaration.</summary>
    /// <returns>The declaration description.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Describe()
    {
        var kind = _kind ?? (Identity.IsFabric ? "fabric" : "virtual");
        var where = Identity.OnlyOn is { } platform ? $"{platform} only" : "every platform";
        return $"{Identity}: {kind}, {where}{string.Concat(_facts.Select(fact => ", " + fact))}";
    }
}
