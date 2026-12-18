using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Assimalign.Cohesion.Templates.Tests;

internal sealed class TemplateWorkspace : IDisposable
{
    private bool _installed;
    internal string Root { get; } = Path.Combine(TemplateRepository.Root, "_out", "verify-39", "w", Guid.NewGuid().ToString("N")[..8]);

    internal TemplateWorkspace()
    {
        Directory.CreateDirectory(Root);
        // Consumers stay inside the permitted repository, but must not inherit its build targets.
        File.WriteAllText(Path.Combine(Root, "Directory.Build.targets"), "<Project />");
    }

    internal async Task InstallAsync(CancellationToken cancellationToken = default)
    {
        string packageDirectory = Path.Combine(Root, "pack");
        await RunAsync(TemplateRepository.Root,
            ["pack", Path.Combine(TemplateRepository.ProjectRoot, "src", "Assimalign.Cohesion.Templates.csproj"), "-c", "Release", "-o", packageDirectory, "--nologo"], cancellationToken);
        string package = Directory.GetFiles(packageDirectory, "*.nupkg").Single();
        await RunAsync(Root, ["new", "install", package], cancellationToken);
        _installed = true;
    }

    internal Task<string> InstantiateAsync(string template, string name,
        string? applicationName = null, CancellationToken cancellationToken = default)
        => InstantiateAsync(template, name, applicationName is null ? [] : ["--applicationName", applicationName], cancellationToken);

    internal async Task<string> InstantiateAsync(string template, string name,
        IReadOnlyList<string> extraArguments, CancellationToken cancellationToken = default)
    {
        string output = Path.Combine(Root, Guid.NewGuid().ToString("N")[..8]);
        await RunAsync(Root, ["new", template, "-n", name, "-o", output, "--no-update-check", .. extraArguments], cancellationToken);
        return output;
    }

    internal Task BuildAsync(string output, CancellationToken cancellationToken = default)
        => BuildAsync(output, [], cancellationToken);

    internal async Task BuildAsync(string output, IReadOnlyList<string> properties, CancellationToken cancellationToken = default)
    {
        string globalPath = Path.Combine(output, "global.json");
        JsonObject global = JsonNode.Parse(File.ReadAllText(globalPath))!.AsObject();
        JsonObject sdks = global["msbuild-sdks"]!.AsObject();
        foreach (string id in sdks.Select(entry => entry.Key).ToArray())
        {
            sdks[id] = JsonValue.Create(TemplateRepository.FeedVersion);
        }

        File.WriteAllText(globalPath, global.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        new XDocument(new XElement("configuration",
            new XElement("packageSources", new XElement("clear"),
                new XElement("add", new XAttribute("key", "cohesion-smoke"), new XAttribute("value", TemplateRepository.Feed)),
                new XElement("add", new XAttribute("key", "nuget.org"), new XAttribute("value", "https://api.nuget.org/v3/index.json"))),
            new XElement("packageSourceMapping",
                new XElement("packageSource", new XAttribute("key", "cohesion-smoke"),
                    new XElement("package", new XAttribute("pattern", "Assimalign.Cohesion.*"))),
                new XElement("packageSource", new XAttribute("key", "nuget.org"),
                    new XElement("package", new XAttribute("pattern", "*"))))))
            .Save(Path.Combine(output, "nuget.config"));
        await RunAsync(output, ["build", "--nologo", "-m:1", "-nr:false", .. properties], cancellationToken);
    }

    /// <summary>
    /// Starts a built Web application's apphost on a free loopback port and returns the body of a
    /// GET to <paramref name="path"/>, optionally checking additional responses on the same server.
    /// The endpoint arrives through configuration (the command line), which a plain entry-point
    /// application binds without any UseServer call.
    /// </summary>
    internal async Task<string> GetFromBuiltWebApplicationAsync(string output, string name, string path,
        CancellationToken cancellationToken = default, Func<HttpClient, CancellationToken, Task>? verifyAsync = null)
    {
        string executableName = OperatingSystem.IsWindows() ? name + ".exe" : name;
        string executable = Directory.GetFiles(Path.Combine(output, "bin"), executableName, SearchOption.AllDirectories)
            .Where(candidate => File.Exists(Path.Combine(Path.GetDirectoryName(candidate)!, name + ".dll")))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .First();

        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("--Http:Endpoints:Test:Host=127.0.0.1");
        start.ArgumentList.Add($"--Http:Endpoints:Test:Port={port}");

        var log = new StringBuilder();
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}.");
        process.OutputDataReceived += (_, line) => { lock (log) { log.AppendLine(line.Data); } };
        process.ErrorDataReceived += (_, line) => { lock (log) { log.AppendLine(line.Data); } };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            using var client = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(5)
            };
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            string body;
            while (true)
            {
                if (process.HasExited)
                {
                    throw new InvalidOperationException($"{name} exited {process.ExitCode} before answering:\n{log}");
                }

                try
                {
                    body = await client.GetStringAsync(path, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (HttpRequestException) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                }
            }

            if (verifyAsync is not null)
            {
                await verifyAsync(client, cancellationToken).ConfigureAwait(false);
            }

            return body;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            File.AppendAllText(Path.Combine(Root, "dotnet.log"), $"{executable} (port {port})\n{log}\n");
        }
    }

    internal async Task<string> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["DOTNET_CLI_HOME"] = Path.Combine(Root, "cli");
        start.Environment["NUGET_PACKAGES"] = Path.Combine(Root, "nuget");
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dotnet.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }

        string result = await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false);
        File.AppendAllText(Path.Combine(Root, "dotnet.log"), $"dotnet {string.Join(' ', arguments)}\n{result}\n");
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"dotnet {string.Join(' ', arguments)} exited {process.ExitCode} in {workingDirectory}:\n{result}");
        }

        return result;
    }

    public void Dispose()
    {
        try
        {
            if (_installed)
            {
                RunAsync(Root, ["new", "uninstall", "Assimalign.Cohesion.Templates"]).GetAwaiter().GetResult();
            }
        }
        finally
        {
            // Keep logs and emitted projects reviewable; isolated package extracts are disposable.
            foreach (string name in new[] { "cli", "nuget" })
            {
                string directory = Path.GetFullPath(Path.Combine(Root, name));
                if (!directory.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Workspace cleanup escaped its owned directory.");
                }

                try
                {
                    if (Directory.Exists(directory))
                    {
                        Directory.Delete(directory, recursive: true);
                    }
                }
                catch (IOException)
                {
                    // A build server may still hold an extract; the workspace is isolated and retained.
                }
                catch (UnauthorizedAccessException)
                {
                    // Preserve the original test result if the OS delays releasing package files.
                }
            }
        }
    }
}
