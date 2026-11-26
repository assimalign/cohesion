using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Hosting.Internal;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.Hosting;

/// <summary>
/// Hosts a built fabric application.
/// </summary>
public sealed class FabricApplication : Host<FabricApplicationContext>, IFabricApplication
{
    private const string usage =
        "usage: dotnet run [-- emit [--view <platform>] | what-if --env <name> | deploy --env <name>]";

    private int _ran;

    internal FabricApplication(FabricApplicationContext context) : base(new FabricHostOptions())
    {
        Context = context;
    }

    /// <summary>Gets the fabric application context.</summary>
    public override FabricApplicationContext Context { get; }

    IFabricApplicationContext IFabricApplication.Context => Context;

    /// <inheritdoc />
    public Task<int> RunAsync(string[]? args)
    {
        if (Interlocked.Exchange(ref _ran, 1) != 0)
        {
            throw new InvalidOperationException(ErrorMessages.ApplicationAlreadyRun);
        }
        if (ReadArguments(args ?? [], out var command, out var value) is { } mistake)
        {
            Console.WriteLine(mistake);
            Console.WriteLine(usage);
            return Task.FromResult(2);
        }

        var runner = (IFabricApplicationRunner?)Context.ServiceProvider.GetService(typeof(IFabricApplicationRunner))
            ?? new DefaultFabricApplicationRunner();
        return runner.RunAsync(Context.Definition(command, value), CancellationToken.None);
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsync(bool disposing)
    {
        try
        {
            await base.DisposeAsync(disposing).ConfigureAwait(false);
        }
        finally
        {
            if (disposing)
            {
                await Context.DisposeCompositionAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Creates a builder with a fixed set of target platforms.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <param name="targetPlatform">The first platform targeted by the application.</param>
    /// <param name="moreTargetPlatforms">Additional platforms targeted by the application.</param>
    /// <returns>A builder for the application.</returns>
    /// <exception cref="ArgumentException">A platform is null or duplicated.</exception>
    /// <exception cref="FabricDeclarationException">The application name is invalid.</exception>
    public static FabricApplicationBuilder CreateBuilder(
        string name, FabricApplicationTarget targetPlatform, params FabricApplicationTarget[] moreTargetPlatforms)
    {
        FabricApplicationTarget[] platforms = [targetPlatform, .. moreTargetPlatforms];
        if (platforms.Any(platform => platform is null))
        {
            throw new ArgumentException(ErrorMessages.NullTargetPlatform);
        }
        var twice = platforms.GroupBy(platform => platform).FirstOrDefault(group => group.Count() > 1);
        if (twice is not null)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateTargetPlatform, twice.Key));
        }
        return new(FabricDeclarationException.ThrowIfInvalidName(name, "an application name"), platforms);
    }

    private string? ReadArguments(string[] args, out string command, out string? selectedValue)
    {
        command = args.Length == 0 ? "run" : args[0];
        selectedValue = null;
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
        if (option == "--view" && value is not null && !Context.TargetPlatforms.Any(platform => platform.Name == value))
        {
            return $"'{value}' is not a platform of '{Context.Name}'. Its platforms are: "
                + $"{string.Join(", ", Context.TargetPlatforms)}.";
        }
        selectedValue = value;
        return null;
    }

    private sealed class FabricHostOptions : HostOptions<FabricApplicationContext>;
}
