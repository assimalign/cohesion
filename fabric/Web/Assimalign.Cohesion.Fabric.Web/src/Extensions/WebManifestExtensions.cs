namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>Provides typed access to Web resources in an application manifest.</summary>
public static class WebManifestExtensions
{
    extension(ApplicationManifest manifest)
    {
        /// <summary>Gets the Web resources in the manifest.</summary>
        public WebManifestSection Web => new(manifest);
    }
}
