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
    private readonly List<ResourcePort> _ports = new();
    private readonly List<string> _facts = new();
    private readonly Dictionary<string, string[]> _remembered = new();
    private WorkloadClass? _declaredClass;
    private string? _composite;

    /// <summary>Creates a context that records facts and references for a resource declaration.</summary>
    /// <param name="app">The owning application builder.</param>
    /// <param name="identity">The identity of the resource being declared.</param>
    /// <param name="predefined">The resource-type defaults, if any.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public DeclarationContext(IFabricApplicationBuilder app, ResourceIdentity identity, Predefined? predefined)
    {
        this._app = app;
        Identity = identity;
        Predefined = predefined;
        _ports.AddRange(predefined?.Ports ?? []);
    }

    /// <summary>
    /// Gets the identity of the resource being declared.
    /// </summary>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ResourceIdentity Identity { get; }
    /// <summary>
    /// Gets the type defaults used for this declaration.
    /// </summary>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Predefined? Predefined { get; }
    internal IReadOnlyList<ResourcePort> Ports => _ports.AsReadOnly();
    /// <summary>Gets whether the declaration describes a physical resource.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool IsPhysical => Predefined is not null || _composite is not null;

    /// <summary>
    /// Gets the final instance range reported by the declaration, if any.
    /// </summary>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Scale? Scale { get; private set; }

    /// <summary>
    /// Creates a refusal that names the resource.
    /// </summary>
    /// <param name="message">The reason the declaration is refused.</param>
    /// <returns>The exception describing the refusal.</returns>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public InvalidOperationException Refuse(string message) => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourceDeclarationRefusal, Identity.Name, message));

    /// <summary>
    /// Validates that the program has a single source and that a supplied image name is well formed.
    /// </summary>
    /// <param name="project">The program project, if supplied.</param>
    /// <param name="image">The program image, if supplied.</param>
    /// <exception cref="InvalidOperationException">The declaration supplies neither or both sources, or the image name is invalid.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Source(Project? project, string? image)
    {
        if ((project is null) == (image is null))
        {
            throw Refuse(project is null
        ? ErrorMessages.ProgramSourceMissing
        : ErrorMessages.ProgramSourcesConflict);
        }
        if (image is not null && (image.Length == 0 || image.Any(char.IsWhiteSpace)))
        {
            throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ImageNameInvalid, image));
        }
    }

    /// <summary>
    /// Records the placement class supplied by the declaration.
    /// </summary>
    /// <param name="workloadClass">The placement class selected for the workload.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void ReportClass(WorkloadClass? workloadClass) => _declaredClass = workloadClass;

    /// <summary>
    /// Records the tier names of a composite resource.
    /// </summary>
    /// <param name="tiers">The names of the composite tiers.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void ReportComposite(params string[] tiers) => _composite = string.Join(" and ", tiers);

    /// <summary>
    /// Reports the effective size and its origin.
    /// </summary>
    /// <param name="size">The declared workload size, if supplied.</param>
    /// <param name="tier">The defaults of the tier, if applicable.</param>
    /// <param name="prefix">The prefix for the reported value.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void ReportSize(Size? size, Predefined? tier = null, string prefix = "")
        => _facts.Add($"{prefix}size {size ?? (tier ?? Predefined)?.Size ?? Size.Small} "
            + (size is null ? "(type default)" : "(AppHost)"));

    /// <summary>
    /// Records the effective scale and reports its origin.
    /// </summary>
    /// <param name="scale">The declared instance count or range, if supplied.</param>
    /// <param name="prefix">The prefix for the reported value.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void ReportScale(Scale? scale, string prefix = "")
    {
        Scale = scale ?? 1;
        Identity.Scale = prefix.Length == 0 ? Scale : Identity.Scale;
        _facts.Add($"{prefix}instances {Scale} {(scale is null ? "(type default)" : "(AppHost)")}"
            + InProcessRule("1"));
    }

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
    /// Records the instance count and whether the declaration overrides it.
    /// </summary>
    /// <param name="instances">The instance count supplied by the declaration, if any.</param>
    /// <exception cref="InvalidOperationException">The instance count is less than one.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void ReportInstances(int? instances)
    {
        if (instances is < 1)
        {
            throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.InstanceCountInvalid, instances));
        }
        Identity.Scale = instances ?? 1;
        _facts.Add($"instances {instances ?? 1} {(instances is null ? "(type)" : "(hatch)")}" + InProcessRule("1"));
    }

    /// <summary>
    /// Reports the effective storage size and its origin.
    /// </summary>
    /// <param name="storage">The requested storage size, if supplied.</param>
    /// <param name="tier">The defaults of the tier, if applicable.</param>
    /// <param name="prefix">The prefix for the reported value.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void ReportStorage(ByteSize? storage, Predefined? tier = null, string prefix = "")
    {
        if ((storage ?? (tier ?? Predefined)?.Storage) is { } size)
        {
            _facts.Add($"{prefix}storage {size} {(storage is null ? "(type default)" : "(AppHost)")}");
        }
    }

    /// <summary>
    /// Validates and records additional ports.
    /// </summary>
    /// <param name="added">The ports contributed by the declaration.</param>
    /// <param name="where">The location described by the diagnostic.</param>
    /// <exception cref="InvalidOperationException">A port name or number/protocol pair is already used.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void AddPorts(IEnumerable<ResourcePort> added, string where)
    {
        foreach (var port in added)
        {
            var same = _ports.FirstOrDefault(other => other.Name == port.Name
                || (other.Number == port.Number && other.Protocol == port.Protocol));
            if (same is not null)
            {
                throw Refuse(Predefined?.Ports.Contains(same) == true
                ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicatePredefinedPort, same.Name, same.Number, same.Protocol, where)
                : string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateDeclaredPort, where, same.Name, same.Number, same.Protocol, port.Name, port.Number, port.Protocol));
            }
            _ports.Add(port);
        }
    }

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
        if (_app.Claim(key, Identity.Name.Value) is { } holder)
        {
            throw Refuse(refuse(holder));
        }
    }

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
    /// Validates the operable setting patterns and reports affected keys.
    /// </summary>
    /// <param name="listed">The patterns supplied by the AppHost.</param>
    /// <param name="settings">The settings assigned to the declaration, if any.</param>
    /// <param name="byType">The patterns made operable by the resource type.</param>
    /// <param name="reserved">The setting sections reserved by the resource type.</param>
    /// <exception cref="InvalidOperationException">A pattern is malformed, redundant, reserved, or names a setting that holds a reference.</exception>
    /// <exception cref="ArgumentException">A pattern contains reference text.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void ReportOperableSettings(
        IReadOnlyList<string> listed,
        Settings? settings,
        IReadOnlyList<string> byType,
        IReadOnlyList<string> reserved)
    {
        static string Key(string key) => key.Replace("__", ":");
        static bool Covers(string pattern, string key)
            => Key(pattern).EndsWith(":*")
                ? Key(key).StartsWith(Key(pattern)[..^1], StringComparison.OrdinalIgnoreCase)
                : string.Equals(Key(pattern), Key(key), StringComparison.OrdinalIgnoreCase);
        var wiring = (settings?.Entries() ?? []).Where(entry => entry.Value.Value.Ref is not null)
            .Select(entry => entry.Key).ToArray();
        for (var index = 0; index < listed.Count; index++)
        {
            var pattern = Declared.Literal(listed[index]);
            if (Key(pattern) == "*")
            {
                throw Refuse(ErrorMessages.OperableSettingsWildcard);
            }
            var segments = Key(pattern).Split(':');
            var named = segments[^1] == "*" ? segments[..^1] : segments;
            if (named.Length == 0 || named.Any(segment => segment.Length == 0 || segment.Contains('*')
                || segment.Any(char.IsWhiteSpace)))
            {
                throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.OperableSettingPatternInvalid, pattern));
            }
            if (reserved.Contains(named[0], StringComparer.OrdinalIgnoreCase))
            {
                var typeLists = byType.Where(key => string.Equals(Key(key).Split(':')[0], named[0],
                    StringComparison.OrdinalIgnoreCase)).ToArray();
                throw Refuse(typeLists.Length == 0
                ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.ReservedOperableSetting, pattern, named[0], Identity.Type)
                : string.Format(CultureInfo.CurrentCulture, ErrorMessages.ListedReservedOperableSetting, pattern, named[0], Identity.Type, string.Join(" and ", typeLists)));
            }
            if (listed.Take(index).FirstOrDefault(other => string.Equals(Key(other), Key(pattern),
                StringComparison.OrdinalIgnoreCase)) is { } first)
            {
                throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateOperableSetting, first, pattern));
            }
            if (segments[^1] != "*" && wiring.FirstOrDefault(key => Covers(pattern, key)) is { } reference)
            {
                throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.OperableSettingReferencesResource, pattern, reference));
            }
        }
        if (byType.Count + listed.Count == 0)
        {
            return;
        }
        var patterns = byType.Concat(listed).ToArray();
        var wired = wiring.Where(key => patterns.Any(pattern => Covers(pattern, key))).ToArray();
        _facts.Add("operable settings "
            + string.Join(" and ", byType.Select(key => $"{key} (type)")
                .Concat(listed.Select(key => $"{key} (AppHost)")))
            + (wired.Length == 0 ? "" : $"; set to a reference, so not operable: {string.Join(" and ", wired)}"));
    }

    /// <summary>
    /// Validates and applies the platform blocks attached at this site.
    /// </summary>
    /// <param name="holder">The object holding the attached blocks, if supplied.</param>
    /// <param name="prefix">The prefix for the reported value.</param>
    /// <param name="tier">The defaults of the tier, if applicable.</param>
    /// <exception cref="InvalidOperationException">A block targets an unavailable platform or refuses the declaration.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Blocks(PlatformBlockHolder? holder, string prefix = "", Predefined? tier = null)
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
            block.Declare(this, new(platform, tier ?? Predefined, prefix + word + " block"));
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

    /// <summary>Formats the facts recorded by this declaration.</summary>
    /// <returns>The declaration description.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Describe()
    {
        var kind = _composite is not null ? $"physical, a composite of {_composite}"
            : Predefined is null ? (Identity.IsFabric ? "fabric" : "virtual")
            : $"physical, class {_declaredClass ?? Predefined.Class}";
        var where = Identity.OnlyOn is { } platform ? $"{platform} only" : "every platform";
        return $"{Identity}: {kind}, {where}{string.Concat(_facts.Select(fact => ", " + fact))}";
    }
}
