using System;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Fabric.Providers.Internal;

using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares the source and portable settings of a low-level workload.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class WorkloadDeclaration : BindableDeclaration, IProgramDeclaration
{
    private ProgramProject? _project;
    private string? _image;
    private ProgramPort[] _ports = [];
    private Scale? _scale;
    private Settings? _settings;
    private bool _stateful;
    private Mount[] _mounts = [];
    private WorkloadClass? _workloadClass;
    private Size? _size;

    void IProgramDeclaration.RunsProject(ProgramProject value) => _project = value;

    /// <summary>
    /// Sets the container image the workload runs.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The image is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public string Image
    {
        set
        {
            Wrote();
            _image = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Image");
        }
    }

    /// <summary>
    /// Sets the ports declared for the workload.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The list or one of its ports is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public DeclarationList<ProgramPort> Ports
    {
        set
        {
            Wrote();
            _ports = FabricDeclarationException.ThrowIfInvalidList(value, "Ports");
        }
    }

    /// <summary>
    /// Sets the instance range for the workload.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The replica range is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public Scale Scale
    {
        set
        {
            Wrote();
            _scale = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Scale");
        }
    }

    /// <summary>
    /// Sets the configuration values delivered to the workload.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The settings map is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public Settings Settings
    {
        set
        {
            Wrote();
            var settings = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Settings");
            IFabricDeclarationMap<SettingValue> map = settings;
            map.Freeze("Settings");
            _settings = settings;
            foreach (var (_, setting) in map.Entries())
            {
                NamesResource(((IFabricDeclaredValue<string>)setting).Source);
            }
        }
    }

    /// <summary>
    /// Sets whether the workload keeps state across restarts.
    /// </summary>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public bool Stateful
    {
        set
        {
            Wrote();
            _stateful = value;
        }
    }

    /// <summary>
    /// Sets the volumes and paths the workload mounts.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The list or one of its mounts is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public DeclarationList<Mount> Mounts
    {
        set
        {
            Wrote();
            _mounts = FabricDeclarationException.ThrowIfInvalidList(value, "Mounts");
            foreach (var mount in _mounts)
            {
                NamesResource(mount.Volume.Identity);
            }
        }
    }

    /// <summary>
    /// Sets the placement class of the workload.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The placement class is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public WorkloadClass Class
    {
        set
        {
            Wrote();
            _workloadClass = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Class");
        }
    }

    /// <summary>
    /// Sets the size selected from the environment's placement sizes.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The size is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public Size Size
    {
        set
        {
            Wrote();
            _size = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Size");
        }
    }

    /// <summary>
    /// Validates and records the workload source, scaling, ports, settings and mounts.
    /// </summary>
    /// <param name="context">The context for the workload.</param>
    /// <exception cref="InvalidOperationException">The source, state, placement class, scale, ports, settings or mounts conflict with the declaration rules.</exception>
    protected override void OnDeclare(IFabricResourceDeclarationContext context)
    {
        context.Source(_project, _image);
        if (_stateful && _workloadClass is not null)
        {
            throw context.Refuse(_workloadClass == WorkloadClass.Stateful
                ? WorkloadsErrorMessages.StatefulClassRedundant
                : string.Format(CultureInfo.CurrentCulture, WorkloadsErrorMessages.StatefulClassConflict, Word(_workloadClass)));
        }
        if (_workloadClass == WorkloadClass.Stateful)
        {
            throw context.Refuse(WorkloadsErrorMessages.StatefulClassRequiresState);
        }
        context.ReportClass(_workloadClass ?? (_stateful ? WorkloadClass.Stateful : null));
        context.ReportSize(_size);
        if (_stateful && _scale is { Max: > 1 })
        {
            throw context.Refuse(WorkloadsErrorMessages.StatefulScaleTooHigh);
        }
        context.ReportScale(_scale);
        context.AddPorts(_ports.Select(ProgramPortDescriptor.Create), "Ports");
        context.ReportSettings(_settings);
        for (var index = 0; index < _mounts.Length; index++)
        {
            var mount = _mounts[index];
            context.Reference(mount.Volume);
            if (_mounts.Take(index).FirstOrDefault(other => other.Path == mount.Path) is { } first)
            {
                throw context.Refuse(string.Format(CultureInfo.CurrentCulture, WorkloadsErrorMessages.MountPathDuplicate,
                    first.Volume.Name, mount.Volume.Name, mount.Path));
            }
            if (mount.Volume.Identity.Tag("accessMode") == "ReadWriteOnce")
            {
                context.Once($"mounts {mount.Volume.Identity}", holder =>
                    string.Format(CultureInfo.CurrentCulture, WorkloadsErrorMessages.MountVolumeAlreadyUsed, mount.Volume.Name, holder));
            }
            context.Fact($"mounts {mount.Volume.Name} at {mount.Path}");
        }
        if (_mounts.Length > 0 && !_stateful)
        {
            throw context.Refuse(WorkloadsErrorMessages.MountRequiresState);
        }
    }

    private static string Word(WorkloadClass workloadClass) => workloadClass == WorkloadClass.Edge ? "Edge"
        : "Stateless";
}
