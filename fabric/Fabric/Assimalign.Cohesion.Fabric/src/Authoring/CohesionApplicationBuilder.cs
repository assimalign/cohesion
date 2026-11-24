using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Records the declarations and dependencies of one application.
/// </summary>
public sealed class CohesionApplicationBuilder : IResourceScope
{
    private const string usage =
        "usage: dotnet run [-- emit [--view <platform>] | what-if --env <name> | deploy --env <name>]";

    private readonly List<DeclarationContext> _resources = new();
    private readonly Dictionary<ResourceDeclaration, string> _waiting = new();
    private readonly Dictionary<string, string> _claims = new();
    private bool _ran;

    internal CohesionApplicationBuilder(string name, Platform[] targetPlatforms)
    {
        Name = name;
        TargetPlatforms = Array.AsReadOnly(targetPlatforms);
        Environment = new EnvironmentSection(this);
        Authorization = new AuthorizationSection(this);
    }

    /// <summary>
    /// Gets the application name.
    /// </summary>
    public string Name { get; }
    /// <summary>
    /// Gets the fixed list of target platforms.
    /// </summary>
    public IReadOnlyList<Platform> TargetPlatforms { get; }

    /// <summary>
    /// Gets the section that declares environment and application dependencies.
    /// </summary>
    public EnvironmentSection Environment { get; }

    /// <summary>
    /// Gets the section for application-level roles and assignments.
    /// </summary>
    public AuthorizationSection Authorization { get; }

    /// <summary>
    /// Reports a compiler error for a declaration made without a section.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <param name="declaration">The declaration to apply.</param>
    [Obsolete("A resource is declared through its section: app.Web.Add<Projects.X>(name, new() { ... }), "
        + "app.Database.Add<Projects.X>(name, new() { ... }), app.Networking.AddExposure(name, new() { ... }).",
        true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Add(string name, object declaration)
    {
    }

    /// <summary>
    /// Prints the declarations for the requested command and completes with its exit code.
    /// </summary>
    /// <param name="args">The command-line arguments.</param>
    /// <returns>A completed task with the command’s exit code.</returns>
    /// <exception cref="InvalidOperationException">The builder has already run, a resource declaration was left unused, or an application role grants nothing.</exception>
    public Task<int> RunAsync(string[]? args)
    {
        if (ReadArguments(args ?? [], out var command) is { } mistake)
        {
            Console.WriteLine(mistake);
            Console.WriteLine(usage);
            return Task.FromResult(2);
        }
        if (_ran)
        {
            throw new InvalidOperationException(ErrorMessages.ApplicationAlreadyRun);
        }
        if (_waiting.Count > 0)
        {
            var (declaration, resource) = _waiting.First();
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.UnusedDeclaration, declaration.GetDeclarationTypeName(), resource));
        }
        Authorization.RefuseRolesOfAbsentAreas([.. _resources.Select(resource => resource.Identity.Type)]);
        _ran = true;
        Console.WriteLine($"{command}: application {Name}, {_resources.Count} declarations, platforms "
            + $"{string.Join(", ", TargetPlatforms)}, role assignments at application scope: "
            + Authorization.Count);
        foreach (var role in Authorization.Definitions)
        {
            Console.WriteLine("  " + role.Describe());
        }
        foreach (var resource in _resources)
        {
            Console.WriteLine("  " + resource.Describe());
        }
        foreach (var read in Environment.Reads())
        {
            Console.WriteLine($"  reads {read}: admitted only if its owner lists \"{Name}\" in AllowBind on it");
        }
        return Task.FromResult(0);
    }

    private string? ReadArguments(string[] args, out string command)
    {
        command = args.Length == 0 ? "run" : args[0];
        var option = command switch
        {
            "run" => null,
            "emit" => "--view",
            "what-if" or "deploy" => "--env",
            _ => "",
        };
        if (option == "")
        {
            return $"'{command}' is not a command. The commands are: emit, what-if, deploy, and none to run.";
        }
        var optionValue = option == "--view" ? "<platform>" : "<name>";
        var options = option is null ? "It has no options" : $"Its option is: {option} {optionValue}";
        string? value = null;
        for (var index = 1; index < args.Length; index += 2)
        {
            if (args[index] != option)
            {
                return $"'{args[index]}' is not an option of {command}. {options}.";
            }
            if (index + 1 == args.Length || value is not null)
            {
                return value is null
                    ? $"{option} of {command} has no value. Write {option} {optionValue}."
                    : $"{option} is written twice. Write it once.";
            }
            value = args[index + 1];
        }
        if (option == "--env" && value is null)
        {
            return $"{command} needs an environment. Write {command} --env <name>.";
        }
        if (option == "--view" && value is not null && !TargetPlatforms.Any(platform => platform.Name == value))
        {
            return $"'{value}' is not a platform of '{Name}'. Its platforms are: "
                + $"{string.Join(", ", TargetPlatforms)}.";
        }
        return null;
    }

    /// <summary>
    /// Gets the number of resources recorded by the builder.
    /// </summary>
    /// <remarks>For verification tools that inspect the builder’s recorded state.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public int Count => _resources.Count;
    /// <summary>
    /// Formats the recorded declaration for the named resource.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <returns>The formatted description.</returns>
    /// <exception cref="InvalidOperationException">The name does not identify exactly one declaration.</exception>
    /// <remarks>For verification tools that inspect the builder’s recorded state.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Describe(string name) => _resources.Single(r => r.Identity.Name.Value == name).Describe();

    internal void RefuseAfterRun(string what)
    {
        if (_ran)
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DeclarationAfterRun, what));
        }
    }

    internal void Wait(ResourceDeclaration declaration, string resource) => _waiting.TryAdd(declaration, resource);

    internal void Arrived(ResourceDeclaration declaration) => _waiting.Remove(declaration);

    internal string? Claim(string key, string holder) => _claims.TryAdd(key, holder) ? null : _claims[key];

    ResourceIdentity IResourceScope.Declare(
        ResourceTypeName type, string name, ResourceDeclaration declaration, Predefined? predefined)
        => Declare(type, name, declaration, predefined, onlyOn: null, runsPrivileged: false);

    internal ResourceIdentity Declare(ResourceTypeName type, string name, ResourceDeclaration declaration,
        Predefined? predefined, Platform? onlyOn, bool runsPrivileged)
    {
        RefuseAfterRun($"The declaration of '{name}'");
        Names.Check(name, "a resource name");
        if (declaration is null)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NullDeclaration, name));
        }
        declaration.Arrived();
        if (_resources.Exists(other => other.Identity.Type == type && other.Identity.Name.Value == name))
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateResourceDeclaration, type, name, Name));
        }
        var needs = predefined?.Needs;
        if (needs is not null && onlyOn is null)
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.UnscopedPlatformRequirements, name, needs, type.Value.Split('.', '/')[1]));
        }
        if (needs is not null && !runsPrivileged)
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.UnsupportedPlatformRequirements, onlyOn, name, needs));
        }
        var identity = new ResourceIdentity(this, null, type, new ResourceName(name), onlyOn);
        var context = new DeclarationContext(this, identity, predefined);
        declaration.Declare(context);
        var sameName = _resources.Find(other => other.IsPhysical && other.Identity.Name.Value == name);
        if (context.IsPhysical && sameName is not null)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateProgramName, name, sameName.Identity.Type));
        }
        identity.Ports = context.Ports;
        _resources.Add(context);
        return identity;
    }
}
