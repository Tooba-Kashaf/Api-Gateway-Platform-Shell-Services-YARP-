namespace Platform.Authorization;

public sealed record AuthorizationRequest(string Action, string Resource);
public sealed record AuthorizationResult(bool Allowed, string? Reason = null)
{
    public static readonly AuthorizationResult Allow = new(true);
    public static AuthorizationResult Deny(string reason) => new(false, reason);
}

/// <summary>
/// The Policy DECISION Point. This library is the enforcement (PEP) side; the
/// actual rules live behind this interface so policy can change WITHOUT
/// redeploying every feature service.
///
/// Two implementations ship here:
///  - <see cref="RoleBasedPolicyDecisionPoint"/>: simple in-process RBAC, good
///    to start with.
///  - Swap in an OPA/Cedar-backed client later by registering a different
///    IPolicyDecisionPoint — no call-site changes needed.
/// </summary>
public interface IPolicyDecisionPoint
{
    ValueTask<AuthorizationResult> EvaluateAsync(
        TenantContext context, AuthorizationRequest request, CancellationToken ct = default);
}

/// <summary>
/// Minimal role→action map. Externalize this (config or a central policy engine)
/// before it grows — compiled rules mean a rule change forces a redeploy of
/// every service that imports this package.
/// </summary>
public sealed class RoleBasedPolicyDecisionPoint : IPolicyDecisionPoint
{
    // action -> roles allowed to perform it
    private static readonly IReadOnlyDictionary<string, string[]> _rules =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["documents:create"] = new[] { "teller", "manager" },
            ["documents:read"]   = new[] { "teller", "manager", "auditor" },
            ["accounts:close"]   = new[] { "manager" },
        };

    public ValueTask<AuthorizationResult> EvaluateAsync(
        TenantContext context, AuthorizationRequest request, CancellationToken ct = default)
    {
        if (_rules.TryGetValue(request.Action, out var allowedRoles)
            && context.Roles.Overlaps(allowedRoles))
        {
            return ValueTask.FromResult(AuthorizationResult.Allow);
        }

        return ValueTask.FromResult(
            AuthorizationResult.Deny($"'{context.SubjectId}' lacks a role for '{request.Action}'."));
    }
}
