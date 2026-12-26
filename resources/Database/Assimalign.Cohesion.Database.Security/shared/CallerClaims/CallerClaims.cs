using System;
using System.Collections.Generic;
using System.Security.Claims;

// Deviates from the repo RootNamespace rule per shared-source design. The Security library and the
// five engines compile this file, so that a login and its event read the same claims of a caller.
namespace Assimalign.Cohesion.Database.Security;

/// <summary>
/// Finds the claims of a caller that say who the caller is and which groups it belongs to.
/// </summary>
/// <remarks>
/// Only the claims of <see cref="ClaimsPrincipal.Identity"/> count. That is the identity that an
/// authenticator has to authenticate, and another identity of the caller may not be.
/// </remarks>
internal static class CallerClaims
{
    private const string subjectClaimType = "sub";
    private const string groupsClaimType = "groups";

    /// <summary>
    /// Finds the claim that names a caller at its issuer: <c>sub</c>, as a token writes it, or the
    /// runtime's own <see cref="ClaimTypes.NameIdentifier"/>.
    /// </summary>
    internal static Claim? FindSubject(ClaimsPrincipal caller)
        => caller.Identity is ClaimsIdentity identity
            ? identity.FindFirst(subjectClaimType) ?? identity.FindFirst(ClaimTypes.NameIdentifier)
            : null;

    /// <summary>
    /// Finds the claims that each name one group of a caller: <c>groups</c>, as a token writes it,
    /// and the runtime's own <see cref="ClaimTypes.GroupSid"/>.
    /// </summary>
    internal static IEnumerable<Claim> FindGroups(ClaimsPrincipal caller)
        => caller.Identity is ClaimsIdentity identity ? identity.FindAll(IsGroup) : [];

    // Claim types compare ignoring case, as they do in the runtime's own searches.
    private static bool IsGroup(Claim claim)
        => string.Equals(claim.Type, groupsClaimType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(claim.Type, ClaimTypes.GroupSid, StringComparison.OrdinalIgnoreCase);
}
