using System;

using Xunit;

namespace Assimalign.Cohesion.VisualStudio.Tests;

internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "The VSIX only publishes Windows host executables.";
        }
    }
}
