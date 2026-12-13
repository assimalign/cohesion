using System;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Application.Hosting.Internal;
using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.Application.Hosting;

/// <summary>
/// A Fabric application: a host that validates its resource model and hands it to the runner when it starts.
/// </summary>
public sealed class Application : Host<ApplicationContext>, IApplication
{
    internal Application(ApplicationContext context) : base(new Options())
    {
        Context = context;
    }

    /// <inheritdoc />
    public override ApplicationContext Context { get; }

    IApplicationContext IApplication.Context => Context;

    Task IApplication.StartAsync(CancellationToken cancellationToken)
        => ((IHost)this).StartAsync(cancellationToken);

    Task IApplication.StopAsync(CancellationToken cancellationToken)
        => ((IHost)this).StopAsync(cancellationToken);

    /// <summary>
    /// Validates every resource definition of the model, then submits the model to the runner. A diagnostic of
    /// severity error stops the start; a warning does not.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the start.</param>
    /// <returns>A task that completes when the runner has accepted the model.</returns>
    /// <exception cref="InvalidOperationException">
    /// At least one definition reported an error. The message lists every error with its resource, its code and
    /// its property path.
    /// </exception>
    protected override async Task OnStartingAsync(CancellationToken cancellationToken = default)
    {
        var errors = new StringBuilder();
        foreach (var definition in Context.Model.Definitions)
        {
            var validation = new ResourceValidationContext();
            await definition.Resource.ValidateAsync(validation, cancellationToken).ConfigureAwait(false);
            foreach (var diagnostic in validation.Diagnostics)
            {
                if (diagnostic.Severity == ResourceDiagnosticSeverity.Error)
                {
                    errors.AppendLine().Append(diagnostic.Path is null
                        ? string.Format(CultureInfo.CurrentCulture, ApplicationErrorMessages.ApplicationModelError,
                            definition.Resource.Id, diagnostic.Code, diagnostic.Message)
                        : string.Format(CultureInfo.CurrentCulture, ApplicationErrorMessages.ApplicationModelErrorAtPath,
                            definition.Resource.Id, diagnostic.Code, diagnostic.Path, diagnostic.Message));
                }
            }
        }
        if (errors.Length > 0)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ApplicationErrorMessages.ApplicationModelInvalid, errors));
        }
        await Context.Runner.RunAsync(Context.Model, cancellationToken).ConfigureAwait(false);
    }

    private sealed class Options : HostOptions<ApplicationContext>;
}
