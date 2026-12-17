using System;

namespace Registry.Web.Utilities.Auth;

/// <summary>
/// An endpoint that a deactivated account still reaches with its ended session, to answer it in its own words: the
/// refresh of the token, which refuses that account with the 401 of a token that cannot be renewed, so the client signs
/// in again. Every other endpoint refuses such an account with the end of the session
/// (<see cref="AdminAuthorizationHandler"/>); an <c>[AllowAnonymous]</c> one (the sign-in, the sign-out) runs no
/// authorization at all.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class EndedSessionAllowedAttribute : Attribute;
