using System;

using Xunit;

// Shared source uses the Database namespace so each model can run its own test assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// A test that needs Unix file semantics, such as changing a file another handle has open.
/// </summary>
internal sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows()) { Skip = "Requires Unix file semantics."; }
    }
}
