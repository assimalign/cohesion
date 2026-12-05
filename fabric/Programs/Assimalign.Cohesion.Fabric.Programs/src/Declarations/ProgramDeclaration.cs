using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the authoring base for a physical resource that runs a program.
/// </summary>
public abstract class ProgramDeclaration : BindableDeclaration, IProgramDeclaration
{
    private ProgramProject? _project;
    private Size? _size;
    private Scale? _scale;
    private Settings? _settings;
    private string[] _operable = [];
    private ProgramHatch? _hatch;

    /// <summary>
    /// Sets the size selected from the environment's placement sizes.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The size is null.</exception>
    /// <exception cref="System.InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public Size Size
    {
        set
        {
            Wrote();
            _size = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Size");
        }
    }

    void IProgramDeclaration.RunsProject(ProgramProject project) => RunsProject(project);

    /// <summary>
    /// Records the program project selected by the declaring verb.
    /// </summary>
    /// <param name="project">The selected program project.</param>
    protected virtual void RunsProject(ProgramProject project) => _project = project;

    /// <summary>
    /// Records the replica range exposed by a predefined program.
    /// </summary>
    /// <param name="value">The allowed range of replica counts.</param>
    /// <exception cref="FabricDeclarationException">The replica range is null.</exception>
    protected void SetScale(Scale value) => _scale = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Scale");

    /// <summary>
    /// Seals the settings map and tracks any resource references it contains.
    /// </summary>
    /// <param name="value">The program's settings.</param>
    /// <exception cref="FabricDeclarationException">The settings map is null.</exception>
    protected void SetSettings(Settings value)
    {
        var settings = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Settings");
        IFabricDeclarationMap<SettingValue> map = settings;
        map.Freeze("Settings");
        _settings = settings;
        foreach (var (_, setting) in map.Entries())
        {
            NamesResource(((IFabricDeclaredValue<string>)setting).Source);
        }
    }

    /// <summary>
    /// Records the setting names or patterns the AppHost delegates to operators.
    /// </summary>
    /// <param name="value">The settings that operators may change.</param>
    /// <exception cref="FabricDeclarationException">The list or one of its items is null.</exception>
    protected void SetOperableSettings(DeclarationList<string> value)
        => _operable = FabricDeclarationException.ThrowIfInvalidList(value, "OperableSettings");

    /// <summary>
    /// Gets the setting names or patterns reserved by the predefined program.
    /// </summary>
    protected virtual IReadOnlyList<string> ReservedSettings => [];
    /// <summary>
    /// Gets the setting names or patterns the predefined program already delegates to operators.
    /// </summary>
    protected virtual IReadOnlyList<string> OperableByType => [];

    /// <summary>
    /// Attaches the workload hatch and seals its platform blocks.
    /// </summary>
    /// <param name="value">The hatch supplying extra workload settings.</param>
    /// <exception cref="FabricDeclarationException">The hatch is null.</exception>
    protected void SetHatch(ProgramHatch value)
    {
        var hatch = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "WorkloadHatch");
        ((IFabricPlatformOptionsCollection)hatch).SealPlatformOptions(ErrorMessages.WorkloadHatchAlreadyAttached);
        _hatch = value;
    }

    /// <summary>
    /// Gets whether the predefined type supplies its program without an AppHost project.
    /// </summary>
    protected virtual bool BringsItsOwnProgram => false;

    /// <summary>
    /// Reports the program source, sizing, settings and hatch options to the declaration context.
    /// </summary>
    /// <param name="context">The context for the predefined program.</param>
    /// <exception cref="FabricDeclarationException">An operable setting contains reference text.</exception>
    /// <exception cref="System.InvalidOperationException">The program source, instance count, settings, hatch ports or platform blocks conflict with the declaration rules.</exception>
    protected override void OnDeclare(IFabricResourceDeclarationContext context)
    {
        if (!BringsItsOwnProgram)
        {
            context.Source(_project, image: null);
        }
        context.ReportSize(_size);
        if (context.ProgramDescriptor?.HasScale == true)
        {
            context.ReportScale(_scale);
        }
        else
        {
            context.ReportInstances(_hatch?.DeclaredInstances);
        }
        context.ReportSettings(_settings);
        context.ReportOperableSettings(_operable, _settings, OperableByType, ReservedSettings);
        _hatch?.Declare(context);
    }
}
