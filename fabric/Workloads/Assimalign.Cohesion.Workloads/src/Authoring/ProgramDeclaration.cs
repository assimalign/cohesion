using System.Collections.Generic;

using Assimalign.Cohesion.Workloads;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides the authoring base for a physical resource that runs a program.
/// </summary>
public abstract class ProgramDeclaration : BindableDeclaration, IProjectDeclaration
{
    private ProgramProject? _project;
    private Size? _size;
    private Scale? _scale;
    private Settings? _settings;
    private string[] _operable = [];
    private WorkloadHatchBase? _hatch;

    /// <summary>Sets the size selected from the environment's placement sizes.</summary>
    public Size Size
    {
        set
        {
            Wrote();
            _size = Declared.NotNull(value, "Size");
        }
    }

    void IProjectDeclaration.RunsProject(ProgramProject value) => _project = value;
    protected void SetScale(Scale value) => _scale = Declared.NotNull(value, "Scale");

    protected void SetSettings(Settings value)
    {
        _settings = Sealed.Map(value, "Settings");
        foreach (var (_, setting) in _settings.Entries())
        {
            NamesResource(setting.Source);
        }
    }

    protected void SetOperableSettings(DeclarationList<string> value)
        => _operable = Declared.List(value, "OperableSettings");

    protected virtual IReadOnlyList<string> ReservedSettings => [];
    protected virtual IReadOnlyList<string> OperableByType => [];

    protected void SetHatch(WorkloadHatchBase value)
    {
        Declared.NotNull(value, "WorkloadHatch")
            .SealBlocks(ErrorMessages.WorkloadHatchAlreadyAttached);
        _hatch = value;
    }

    protected virtual bool BringsItsOwnProgram => false;

    protected override void OnDeclare(DeclarationContext context)
    {
        if (!BringsItsOwnProgram)
        {
            context.Source(_project, image: null);
        }
        context.ReportSize(_size);
        if (context.Predefined?.HasScale == true)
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
