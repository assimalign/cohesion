using System;
using System.IO;

using Xunit;

// Deviates from RootNamespace because all five models run the same read-only file test.
namespace Assimalign.Cohesion.Database.Tests;

internal sealed class ReadOnlyFileFactAttribute : FactAttribute
{
    public ReadOnlyFileFactAttribute()
    {
        // A privileged process can open a read-only file for writing.
        var probe = new FileInfo(Path.GetTempFileName());
        try
        {
            probe.IsReadOnly = true;
            using var handle = File.OpenHandle(probe.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            Skip = "The current process can open a read-only file for writing.";
        }
        catch (UnauthorizedAccessException) { }
        finally
        {
            probe.IsReadOnly = false;
            probe.Delete();
        }
    }
}
