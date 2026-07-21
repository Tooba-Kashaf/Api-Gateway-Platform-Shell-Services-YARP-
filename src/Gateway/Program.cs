using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Platform.Gateway.Middleware;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// 1. Authentication — the gateway's ONLY security job: prove the token is
//    genuine (valid signature, issuer, audience, lifetime). It does NOT make
//    fine-grained authorization decisions — those live in the feature services.
// ---------------------------------------------------------------------------
var jwt = builder.Configuration.GetSection("Jwt");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        var tvp = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwt["Issuer"],
            ValidAudience = jwt["Audience"],
            ClockSkew = TimeSpan.FromSeconds(30),
            // The tenant a token belongs to is a SIGNED claim, never a header.
            // Downstream services derive tenant from this, not from X-Tenant-Id.
            NameClaimType = "sub",
            RoleClaimType = "role",
        };

        // Two modes:
        //  - Production: point Authority at the Identity service's OIDC discovery
        //    endpoint (asymmetric keys, rotated via JWKS).
        //  - Demo/dev: a shared symmetric signing key so the stack runs without a
        //    full OIDC provider. Set Jwt:SigningKey to enable this path.
        var signingKey = jwt["SigningKey"];
        if (!string.IsNullOrWhiteSpace(signingKey))
        {
            tvp.IssuerSigningKey = new SymmetricSecurityKey(
                System.Text.Encoding.UTF8.GetBytes(signingKey));
        }
        else
        {
            options.Authority = jwt["Authority"];
            options.RequireHttpsMetadata = builder.Environment.IsProduction();
        }

        options.TokenValidationParameters = tvp;
    });

// Reject anything unauthenticated at the edge so bad traffic never reaches a
// feature container. Individual routes can still opt into stricter policies.
builder.Services.AddAuthorization(options =>
{
    options.DefaultPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
    options.FallbackPolicy = options.DefaultPolicy;
});

// ---------------------------------------------------------------------------
// 2. Per-tenant rate limiting — partitioned by the verified tenant claim so a
//    single noisy bank can't starve the others.
// ---------------------------------------------------------------------------
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        var tenant = ctx.User.FindFirst(TenantClaims.TenantId)?.Value ?? "anonymous";
        return RateLimitPartition.GetTokenBucketLimiter(tenant, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = 200,
            TokensPerPeriod = 200,
            ReplenishmentPeriod = TimeSpan.FromSeconds(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    });
});

// ---------------------------------------------------------------------------
// 3. YARP reverse proxy — routes/clusters come from appsettings.json.
// ---------------------------------------------------------------------------
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var app = builder.Build();

// Order matters. Correlation first (so everything downstream logs it),
// then authn/authz, then tenant forwarding, then the proxy.
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseMiddleware<TenantForwardingMiddleware>();

app.MapReverseProxy();

app.Run();
