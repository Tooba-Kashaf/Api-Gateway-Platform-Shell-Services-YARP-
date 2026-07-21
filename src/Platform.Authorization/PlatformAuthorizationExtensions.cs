using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Platform.Authorization;

public static class PlatformAuthorizationExtensions
{
    /// <summary>Call from a feature service's Program.cs.</summary>
    public static IServiceCollection AddPlatformAuthorization(this IServiceCollection services)
    {
        services.AddSingleton<TenantContextAccessor>();
        services.AddSingleton<ITenantContextAccessor>(sp => sp.GetRequiredService<TenantContextAccessor>());
        services.AddSingleton<IPolicyDecisionPoint, RoleBasedPolicyDecisionPoint>();
        services.AddScoped<PolicyEnforcer>();
        return services;
    }

    /// <summary>
    /// Resolves the trusted TenantContext from the validated JWT and stashes it
    /// for the request. Place AFTER UseAuthentication/UseAuthorization.
    /// </summary>
    public static IApplicationBuilder UsePlatformTenantContext(this IApplicationBuilder app)
    {
        return app.Use(async (ctx, next) =>
        {
            var accessor = ctx.RequestServices.GetRequiredService<TenantContextAccessor>();
            accessor.Current = ctx.User.ToTenantContext();
            await next();
        });
    }
}

/// <summary>Convenience for call sites: throws 403-friendly on deny.</summary>
public sealed class PolicyEnforcer
{
    private readonly ITenantContextAccessor _tenant;
    private readonly IPolicyDecisionPoint _pdp;

    public PolicyEnforcer(ITenantContextAccessor tenant, IPolicyDecisionPoint pdp)
    {
        _tenant = tenant;
        _pdp = pdp;
    }

    public async ValueTask EnforceAsync(string action, string resource, CancellationToken ct = default)
    {
        var context = _tenant.Current
            ?? throw new UnauthorizedAccessException("No tenant context on request.");
        var result = await _pdp.EvaluateAsync(context, new AuthorizationRequest(action, resource), ct);
        if (!result.Allowed)
            throw new PolicyDeniedException(result.Reason ?? "Denied.");
    }
}

public sealed class PolicyDeniedException(string message) : Exception(message);
