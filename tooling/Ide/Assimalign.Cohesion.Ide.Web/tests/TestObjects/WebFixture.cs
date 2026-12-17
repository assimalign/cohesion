using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.Web.Hosting.Internal;

namespace Assimalign.Cohesion.Ide.Web.Tests.TestObjects;

internal sealed class WebFixture : IAsyncDisposable
{
    internal const string Name = "Assimalign.Cohesion.Ide.Web.WebFixture";
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("cohesion-web-ide-");
    private Process? _process;

    internal string RunDirectory => Path.Combine(_home.FullName, ".cohesion", "run");

    internal async Task StartAsync(bool openApi, bool fail = false, bool yaml = false,
        bool https = false, bool expired = false, CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, Name + (OperatingSystem.IsWindows() ? ".exe" : "")))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            WorkingDirectory = _home.FullName
        };
        start.Environment["HOME"] = _home.FullName;
        start.Environment["USERPROFILE"] = _home.FullName;
        start.Environment["COHESION_ENVIRONMENT"] = "Local";
        if (openApi) { start.ArgumentList.Add("--openapi=true"); }
        if (fail) { start.ArgumentList.Add("--fail-document=true"); }
        if (yaml) { start.ArgumentList.Add("--yaml=true"); }
        if (https) { start.ArgumentList.Add("--https=true"); }
        if (expired) { start.ArgumentList.Add("--expired=true"); }
        _process = Process.Start(start).ShouldNotBeNull();
        while (await _process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line == "READY") { break; }
        }
        _process.HasExited.ShouldBeFalse();

        // Windows resolves SpecialFolder.UserProfile through the known-folder API.
        // Isolate just this child's snapshot for the reader on that platform too.
        string name = DevelopmentDirectory.GetFolderName(_process.Id, Name, "web", 0);
        string folder = Path.Combine(RunDirectory, name);
        if (OperatingSystem.IsWindows() && !Directory.Exists(folder))
        {
            Directory.CreateDirectory(folder);
            string source = Path.Combine(DevelopmentDirectory.DefaultRoot!, name);
            foreach (string file in new[] { WebDevelopmentFile.FileName, DevelopmentManifest.FileName })
            {
                File.Copy(Path.Combine(source, file), Path.Combine(folder, file));
            }
        }
    }

    internal async Task StopAsync(CancellationToken cancellationToken = default)
    {
        using var process = _process;
        _process = null;
        if (process is null || process.HasExited) { return; }
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync();
        }
        finally
        {
            _home.Delete(recursive: true);
        }
    }
}
