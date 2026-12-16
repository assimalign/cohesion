namespace Assimalign.Cohesion.IdentityHub;

/// <summary>
/// Provides the app context for an identity operation.
/// </summary>
public interface IIdentityAppAdapter
{
    /// <summary>
    /// Gets the app context supplied by this adapter.
    /// </summary>
    /// <returns>The app context.</returns>
    IIdentityAppContext GetContext();
}
