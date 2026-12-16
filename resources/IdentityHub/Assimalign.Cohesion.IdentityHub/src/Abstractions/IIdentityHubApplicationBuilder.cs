using System;

namespace Assimalign.Cohesion.IdentityHub;

/// <summary>
/// Defines the contract-only composition seam for an identity hub application.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="AddUser"/> and <see cref="AddGroup"/> declare directory objects in code.
/// The directory serves those objects locked, so they can change only in code.
/// <see cref="IdentityHubApplicationBuilderExtensions"/> provides the forms that take a
/// name or an identifier and a callback.
/// </para>
/// <para>
/// <see cref="AddAudience"/> and <see cref="AddApp"/> configure the issuer directly.
/// The issuer looks up apps by the exact identifier supplied here, independently of
/// <see cref="IIdentityAppRegistry"/>.
/// </para>
/// </remarks>
public interface IIdentityHubApplicationBuilder
{
    /// <summary>
    /// Declares an audience for access tokens issued by this identity hub.
    /// </summary>
    /// <param name="audience">The exact audience identifier.</param>
    /// <returns>The same builder instance for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="audience"/> is empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">The audience is already declared.</exception>
    IIdentityHubApplicationBuilder AddAudience(string audience);

    /// <summary>
    /// Registers an app with the identity hub's OAuth issuer.
    /// </summary>
    /// <param name="appId">
    /// The exact text the token endpoint reads as <c>client_id</c>. For an
    /// <see cref="IdentityAppId"/>, pass its lowercase, hyphenated GUID string.
    /// </param>
    /// <param name="configure">The callback that configures grants, credentials, and audiences.</param>
    /// <returns>The same builder instance for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="appId"/>, <paramref name="configure"/>, or a configured audience is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The identifier, a supplied client secret, or an audience is blank, or an audience is repeated.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The token lifetime is nonpositive or exceeds 24 hours.</exception>
    /// <exception cref="InvalidOperationException">The app is already registered or the application has been built.</exception>
    IIdentityHubApplicationBuilder AddApp(
        string appId,
        Action<IdentityHubAppOptions> configure);

    /// <summary>
    /// Sets the store that holds the identity objects created while the hub runs.
    /// </summary>
    /// <remarks>
    /// The store stays owned by the caller. An application with no store keeps those objects in
    /// memory, in an <see cref="InMemoryIdentityHubStore"/>: they are gone when it stops, and
    /// two nodes do not share them. The objects defined in code never reach the store.
    /// </remarks>
    /// <param name="store">The store.</param>
    /// <returns>The same builder instance for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The application already has a store.</exception>
    IIdentityHubApplicationBuilder AddStore(IIdentityHubStore store);

    /// <summary>
    /// Sets the store that holds the identity objects created while the hub runs, created when
    /// the application is built.
    /// </summary>
    /// <remarks>
    /// The factory is invoked once, with the application's context, and the application owns the
    /// store it returns: a store that is disposable is disposed with the application.
    /// <see cref="IIdentityHubApplicationContext.Directory"/> is not available to the factory,
    /// because the directory is created over the store.
    /// </remarks>
    /// <param name="factory">The factory that creates the store.</param>
    /// <returns>The same builder instance for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="factory"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The application already has a store.</exception>
    IIdentityHubApplicationBuilder AddStore(Func<IIdentityHubApplicationContext, IIdentityHubStore> factory);

    /// <summary>
    /// Defines a user in code. The application serves it locked.
    /// </summary>
    /// <remarks>
    /// A user stored under the same identifier, which a user created under the same name has,
    /// is not served from then on: the one defined here is.
    /// </remarks>
    /// <param name="user">The user.</param>
    /// <returns>The same builder instance for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="user"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// A user with the same identifier or the same name is already defined.
    /// </exception>
    IIdentityHubApplicationBuilder AddUser(IdentityUser user);

    /// <summary>
    /// Defines a group in code. The application serves it locked.
    /// </summary>
    /// <remarks>
    /// A group stored under the same identifier, which a group created under the same name has,
    /// is not served from then on: the one defined here is.
    /// </remarks>
    /// <param name="group">The group.</param>
    /// <returns>The same builder instance for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="group"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// A group with the same identifier or the same name is already defined.
    /// </exception>
    IIdentityHubApplicationBuilder AddGroup(IdentityGroup group);

    /// <summary>
    /// Builds the identity hub application.
    /// </summary>
    /// <returns>The configured identity hub application.</returns>
    IIdentityHubApplication Build();
}
