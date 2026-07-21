using System.Security.Claims;

namespace Platform.Authorization;

/// <summary>The resolved, TRUSTED tenant + subject for the current request.</summary>
public sealed record TenantContext(string TenantId, string SubjectId, IReadOnlySet<string> Roles);

public interface ITenantContextAccessor
{
    /// <summary>Null until the tenant middleware has run for the current request.</summary>
    TenantContext? Current { get; }
}

internal sealed class TenantContextAccessor : ITenantContextAccessor
{
    private static readonly AsyncLocal<TenantContext?> _current = new();
    public TenantContext? Current
    {
        get => _current.Value;
        internal set => _current.Value = value;
    }
}

public static class ClaimTypesEx
{
    public const string TenantId = "tenant_id";
    public const string Role = "role";
}

internal static class ClaimsPrincipalExtensions
{
    public static TenantContext? ToTenantContext(this ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true) return null;

        // Tenant comes ONLY from the signed JWT claim — never from X-Tenant-Id.
        var tenantId = user.FindFirst(ClaimTypesEx.TenantId)?.Value;
        var subjectId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                        ?? user.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(subjectId))
            return null;

        var roles = user.FindAll(ClaimTypesEx.Role)
            .Concat(user.FindAll(ClaimTypes.Role))
            .Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return new TenantContext(tenantId, subjectId, roles);
    }
}
