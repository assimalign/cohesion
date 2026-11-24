using System;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Creates the builder for an application and its target platforms.
/// </summary>
public static class CohesionApplication
{
    /// <summary>
    /// Creates a builder with a fixed set of target platforms.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <param name="targetPlatform">The first platform targeted by the application.</param>
    /// <param name="moreTargetPlatforms">Additional platforms targeted by the application.</param>
    /// <returns>A builder for the application.</returns>
    /// <exception cref="ArgumentException">A platform is null or duplicated, or the application name is invalid.</exception>
    public static CohesionApplicationBuilder CreateBuilder(
        string name, Platform targetPlatform, params Platform[] moreTargetPlatforms)
    {
        Platform[] platforms = [targetPlatform, .. moreTargetPlatforms];
        if (platforms.Any(platform => platform is null))
        {
            throw new ArgumentException(ErrorMessages.NullTargetPlatform);
        }
        var twice = platforms.GroupBy(platform => platform).FirstOrDefault(group => group.Count() > 1);
        if (twice is not null)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateTargetPlatform, twice.Key));
        }
        return new(Names.Check(name, "an application name"), platforms);
    }
}
