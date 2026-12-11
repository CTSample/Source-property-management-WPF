using PropertyInsurance.Core;

namespace PropertyInsurance.Core.Security;

public static class AuthorizationRules
{
    public static void Ensure(
        UserSession? session,
        DateTimeOffset now,
        params UserRole[] allowedRoles)
    {
        if (session is null || session.IsExpired(now))
        {
            throw new AuthenticationException("Your session has expired. Sign in again.");
        }

        if (!allowedRoles.Contains(session.Role))
        {
            throw new AuthorizationException("Your role is not permitted to perform this operation.");
        }
    }
}
