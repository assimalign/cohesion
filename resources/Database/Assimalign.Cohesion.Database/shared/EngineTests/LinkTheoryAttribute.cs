using System;
using System.IO;

using Xunit;

// Deviates from RootNamespace because all five models run the same link tests.
namespace Assimalign.Cohesion.Database.Tests;

internal sealed class LinkTheoryAttribute : TheoryAttribute
{
    public LinkTheoryAttribute() => Skip = GetSkipReason();

    internal static bool LacksLinkPrivilege(IOException error)
        => OperatingSystem.IsWindows() && (error.HResult & 0xffff) == 1314;

    internal static string? GetSkipReason()
    {
        if (!OperatingSystem.IsWindows()) { return null; }
        string directory = Path.Combine(Path.GetTempPath(), "cohesion-link-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string target = Path.Combine(directory, "target");
            File.WriteAllBytes(target, [1]);
            try { File.CreateSymbolicLink(Path.Combine(directory, "link"), target); }
            catch (IOException error) when (LacksLinkPrivilege(error))
            {
                if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
                { return "Windows file symbolic links require a privilege unavailable to this process: " + error.Message; }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            { } // Leave Skip unset so the test body reports the failure.
        }
        finally { Directory.Delete(directory, true); }
        return null;
    }
}
