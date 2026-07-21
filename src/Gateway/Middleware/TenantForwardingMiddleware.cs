namespace Platform.Gateway.Middleware;

public static class TenantClaims
{
    /// <summary>Claim type that carries the tenant (bank) id inside the signed JWT.</summary>
    public const string TenantId = "tenant_id";
    public const string TenantHeader = "X-Tenant-Id";
}

/// <summary>
/// Copies the tenant id FROM THE VERIFIED JWT CLAIM into an X-Tenant-Id request
/// header for downstream convenience/logging.
///
/// TRUST BOUNDARY: this header is a hint, not an authority. Feature services
/// MUST still validate the JWT and derive the real tenant from the signed claim
/// (that is what the shared Platform.Authorization library does). Never let a
/// service trust X-Tenant-Id on its own — if a service is ever reachable
/// off-gateway, a spoofed header would mean cross-tenant data access.
///
/// We also strip any client-supplied X-Tenant-Id so a caller can't inject one.
/// </summary>
public sealed class TenantForwardingMiddleware
{
    private readonly RequestDelegate _next;

    public TenantForwardingMiddleware(RequestDelegate next) => _next = next;

    public async Task Invoke(HttpContext context)
    {
        // Drop anything the client tried to send — the gateway is the only writer.
        context.Request.Headers.Remove(TenantClaims.TenantHeader);

        var tenantId = context.User.FindFirst(TenantClaims.TenantId)?.Value;
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            context.Request.Headers[TenantClaims.TenantHeader] = tenantId;
        }

        await _next(context);
    }
}
