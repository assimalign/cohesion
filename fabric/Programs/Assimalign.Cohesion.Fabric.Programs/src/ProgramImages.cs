using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Resolves published images for the program resources in an AppHost model.
/// </summary>
public sealed record ProgramImages
{
    private static readonly TimeSpan _outputDrainTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets the registry host and optional repository prefix for a build. An empty value uses the local engine.
    /// </summary>
    public string? Registry { get; init; }

    /// <summary>
    /// Gets the JSON image map to read in place of building images.
    /// </summary>
    public string? ImagesFile { get; init; }

    /// <summary>
    /// Gets the AppHost project to build when no image map is supplied.
    /// </summary>
    public string? ProjectFile { get; init; }

    /// <summary>
    /// Gets the archive destination for the program images.
    /// </summary>
    public string? Archive { get; init; }

    /// <summary>
    /// Gets the configuration used to publish the programs. The SDK defaults to Release.
    /// </summary>
    public string? Configuration { get; init; }

    /// <summary>
    /// Resolves images and returns a model with the missing program images filled in.
    /// </summary>
    /// <param name="model">The AppHost model.</param>
    /// <param name="cancellationToken">The cancellation token for the build and file read.</param>
    /// <returns>The model with images applied, or the original model if no images are needed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="model"/> is null.</exception>
    /// <exception cref="InvalidDataException">The image map is not a JSON object of strings.</exception>
    /// <exception cref="InvalidOperationException">A required setting or image is missing, or the build fails.</exception>
    public async Task<ResourceModel> ApplyAsync(ResourceModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!model.Definitions.Any(static definition => NeedsImage(definition.Resource)))
        {
            return model;
        }

        Dictionary<string, string> images;
        if (ImagesFile is { } imagesFile)
        {
            images = await ReadImagesAsync(imagesFile, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(ProjectFile))
            {
                throw new InvalidOperationException(ErrorMessages.ImageSourceRequired);
            }

            string temporaryFile = Path.GetTempFileName();
            try
            {
                await BuildImagesAsync(ProjectFile, temporaryFile, cancellationToken).ConfigureAwait(false);
                images = await ReadImagesAsync(temporaryFile, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                File.Delete(temporaryFile);
            }
        }

        var definitions = new ResourceDefinition[model.Definitions.Count];
        for (int index = 0; index < definitions.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var definition = model.Definitions[index];
            var resource = definition.Resource;
            if (resource is IProgramResource programResource && NeedsImage(resource))
            {
                var project = ((ProgramResourceProperties)resource.Properties!).Program?.ProjectPath;
                if (string.IsNullOrWhiteSpace(project) || !images.TryGetValue(project, out string? image) || string.IsNullOrWhiteSpace(image))
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.ImageReferenceMissing, resource.Id, project));
                }

                definition = new ResourceDefinition(programResource.WithImage(image, resource.DependsOn), definition.Category);
            }
            definitions[index] = definition;
        }
        return new ResourceModel(model.Scope, definitions);
    }

    private static bool NeedsImage(Resource resource)
        => resource is IProgramResource && resource.Properties is ProgramResourceProperties properties
            && string.IsNullOrWhiteSpace(properties.Program?.Image);

    private static async Task<Dictionary<string, string>> ReadImagesAsync(string path, CancellationToken cancellationToken)
    {
        using var file = File.OpenRead(path);
        try
        {
            var images = await JsonSerializer.DeserializeAsync(file, ProgramImagesJsonContext.Default.ImageReferences, cancellationToken)
                .ConfigureAwait(false);
            if (images is null || images.Values.Any(static image => image is null))
            {
                throw new JsonException();
            }
            return images;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.ImageFileInvalid, path), exception);
        }
    }

    private async Task BuildImagesAsync(string projectFile, string imagesFile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string project = Path.GetFullPath(projectFile);
        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = Path.GetDirectoryName(project)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("build");
        start.ArgumentList.Add(project);
        start.ArgumentList.Add("-t:CohesionPublishProgramImages");
        start.ArgumentList.Add("-nodeReuse:false");
        start.ArgumentList.Add("-p:UseSharedCompilation=false");
        start.ArgumentList.Add("-p:CohesionProgramImagesFile=" + EscapePropertyValue(imagesFile));
        start.ArgumentList.Add("-p:CohesionProgramImageRegistry=" + EscapePropertyValue(Registry ?? string.Empty));
        if (Archive is { } archive)
        {
            start.ArgumentList.Add("-p:CohesionProgramImageArchive=" + EscapePropertyValue(archive));
        }
        if (Configuration is { } configuration)
        {
            start.ArgumentList.Add("-p:CohesionProgramImageConfiguration=" + EscapePropertyValue(configuration));
        }
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";

        using var process = Process.Start(start) ?? throw new InvalidOperationException(ErrorMessages.ImageBuildStartFailed);
        using var standardOutput = process.StandardOutput;
        using var standardError = process.StandardError;
        using var stopReading = new CancellationTokenSource();
        var output = new ConcurrentQueue<string>();
        var errors = new ConcurrentQueue<string>();
        var consoleOut = Console.Out;
        var consoleError = Console.Error;
        var readToken = stopReading.Token;
        var readers = Task.WhenAll(
            Task.Run(() => ForwardOutputAsync(standardOutput, consoleOut, output, readToken)),
            Task.Run(() => ForwardOutputAsync(standardError, consoleError, errors, readToken)));
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // The process exited between the check and the kill.
                }
            }
            throw;
        }
        finally
        {
            try
            {
                // A descendant can still hold a write handle after the build process exits.
                await readers.WaitAsync(_outputDrainTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                stopReading.Cancel();
                _ = readers.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ImageBuildFailed, process.ExitCode, Environment.NewLine + string.Concat(output) + string.Concat(errors)));
        }
    }

    private static string EscapePropertyValue(string value)
        => value.Replace("%", "%25", StringComparison.Ordinal)
            .Replace(";", "%3B", StringComparison.Ordinal)
            .Replace(",", "%2C", StringComparison.Ordinal);

    private static async Task ForwardOutputAsync(StreamReader source, TextWriter destination, ConcurrentQueue<string> output,
        CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        int length;
        while ((length = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            output.Enqueue(new string(buffer, 0, length));
            await destination.WriteAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
    }
}
