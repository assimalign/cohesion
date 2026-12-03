using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Assimalign.Cohesion.Fabric.Internal;

internal sealed class ProgramDeclarationContext
{
    private static readonly ConditionalWeakTable<ResourceIdentity, ProgramDeclarationContext> _programs = new();
    private readonly List<ProgramPortDescriptor> _ports;

    private ProgramDeclarationContext(ProgramDescriptor? defaults)
    {
        Defaults = defaults;
        _ports = [.. defaults?.Ports ?? []];
    }

    internal ProgramDescriptor? Defaults { get; }
    internal WorkloadClass? Class { get; set; }
    internal string? Composite { get; set; }
    internal Scale? Scale { get; set; }
    internal Scale? ResourceScale { get; set; }
    internal IReadOnlyList<ProgramPortDescriptor>? Ports { get; private set; }

    internal static ProgramDeclarationContext? Find(ResourceIdentity identity)
        => _programs.TryGetValue(identity, out var program) ? program : null;

    internal static ProgramDeclarationContext For(IFabricResourceDeclarationContext context, ProgramDescriptor? defaults = null)
    {
        if (Find(context.Identity) is { } program)
        {
            return program;
        }

        program = new(defaults);
        _programs.Add(context.Identity, program);
        context.CompleteWith(program.Complete);
        return program;
    }

    internal void AddPorts(IFabricResourceDeclarationContext context, IEnumerable<ProgramPortDescriptor> added, string where)
    {
        foreach (var port in added)
        {
            var same = _ports.FirstOrDefault(other => other.Name == port.Name
                || (other.Number == port.Number && other.Protocol == port.Protocol));
            if (same is not null)
            {
                throw context.Refuse(Defaults?.Ports.Contains(same) == true
                    ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicatePredefinedPort, same.Name, same.Number, same.Protocol, where)
                    : string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateDeclaredPort, where, same.Name, same.Number, same.Protocol, port.Name, port.Number, port.Protocol));
            }
            _ports.Add(port);
        }
    }

    private string? Complete(IFabricResourceDeclarationContext context)
    {
        Ports = _ports.AsReadOnly();
        if (Defaults is null && Composite is null)
        {
            return null;
        }

        var identity = context.Identity;
        if (context.Claim($"program {identity.Name}", identity.Type.Value) is { } previous)
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateProgramName, identity.Name, previous));
        }

        return Composite is { } tiers
            ? $"physical, a composite of {tiers}"
            : $"physical, class {Class ?? Defaults!.Class}";
    }
}
