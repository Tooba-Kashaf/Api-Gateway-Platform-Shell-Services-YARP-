using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Platform.Accounts;
using Platform.Audit.Contracts;
using Platform.Audit.Outbox;
using Platform.Authorization;

var builder = WebApplication.CreateBuilder(args);
var jwt = builder.Configuration.GetSection("Jwt");

// Swagger with the Authorize button (same as Documents).
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "Accounts API", Version = "v1" });
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Paste the access_token from Identity (no 'Bearer ' prefix).",
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" },
            },
            Array.Empty<string>()
        }
    });
});

// --- Same shell setup as any feature service: validate JWT, tenant context, RBAC. ---
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwt["Issuer"],
            ValidAudience = jwt["Audience"],
            NameClaimType = "sub",
            RoleClaimType = "role",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt["SigningKey"]!)),
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddPlatformAuthorization();

builder.Services.AddDbContext<AccountsDbContext>(o =>
    o.UseNpgsql(builder.Configuration.GetConnectionString("Accounts")));
builder.Services.AddScoped<IOutboxDbContext>(sp => sp.GetRequiredService<AccountsDbContext>());
builder.Services.AddScoped<IAuditRecorder, AuditRecorder>();

builder.Services.AddSingleton<IEventPublisher>(_ => new RabbitMqEventPublisher(new RabbitMqOptions
{
    HostName = builder.Configuration["RabbitMq:HostName"] ?? "localhost",
    UserName = builder.Configuration["RabbitMq:UserName"] ?? "guest",
    Password = builder.Configuration["RabbitMq:Password"] ?? "guest",
}));
builder.Services.AddHostedService<OutboxRelay<AccountsDbContext>>();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
    for (var attempt = 1; ; attempt++)
    {
        try { db.Database.EnsureCreated(); break; }
        catch when (attempt < 15) { Thread.Sleep(TimeSpan.FromSeconds(2)); }
    }
}

app.UseSwagger();
app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "Accounts API v1"));

app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (PolicyDeniedException ex)
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsJsonAsync(new { error = "forbidden", reason = ex.Message });
    }
});

app.UseAuthentication();
app.UseAuthorization();
app.UsePlatformTenantContext();

app.MapGet("/", () => "Accounts feature service.");

// helper: stage an audit event for this request
static void Audit(IAuditRecorder audit, TenantContext t, HttpContext http, string action, string resource, string? details = null) =>
    audit.Record(new AuditEvent
    {
        EventId = Guid.NewGuid(),
        TenantId = t.TenantId,
        SubjectId = t.SubjectId,
        Action = action,
        Resource = resource,
        CorrelationId = http.Request.Headers["X-Correlation-ID"],
        OccurredAt = DateTimeOffset.UtcNow,
        Details = details,
    });

// CREATE — teller or manager
app.MapPost("/accounts", async (
    CreateAccount input, PolicyEnforcer policy, ITenantContextAccessor tenantAccessor,
    IAuditRecorder audit, AccountsDbContext db, HttpContext http) =>
{
    await policy.EnforceAsync("accounts:create", "account");
    var tenant = tenantAccessor.Current!;
    var acct = new Account
    {
        Id = Guid.NewGuid(),
        TenantId = tenant.TenantId,
        AccountNumber = input.AccountNumber,
        Holder = input.Holder,
        CreatedBy = tenant.SubjectId,
        CreatedAt = DateTimeOffset.UtcNow,
    };
    db.Accounts.Add(acct);
    Audit(audit, tenant, http, "accounts:create", $"account/{acct.Id}", $"{{\"accountNumber\":\"{input.AccountNumber}\"}}");
    await db.SaveChangesAsync();
    return Results.Created($"/accounts/{acct.Id}", new { acct.Id, acct.AccountNumber, acct.Status });
})
.RequireAuthorization();

// READ — teller, manager, or auditor (tenant-scoped + audited)
app.MapGet("/accounts", async (
    PolicyEnforcer policy, ITenantContextAccessor tenantAccessor,
    IAuditRecorder audit, AccountsDbContext db, HttpContext http) =>
{
    await policy.EnforceAsync("accounts:read", "account");
    var tenant = tenantAccessor.Current!;
    var accounts = await db.Accounts
        .Where(a => a.TenantId == tenant.TenantId)
        .Select(a => new { a.Id, a.AccountNumber, a.Holder, a.Status, a.CreatedBy })
        .ToListAsync();
    Audit(audit, tenant, http, "accounts:read", "account/list", $"{{\"count\":{accounts.Count}}}");
    await db.SaveChangesAsync();
    return Results.Ok(accounts);
})
.RequireAuthorization();

// CLOSE — MANAGER ONLY (shows a stricter permission than create/read)
app.MapPost("/accounts/{id:guid}/close", async (
    Guid id, PolicyEnforcer policy, ITenantContextAccessor tenantAccessor,
    IAuditRecorder audit, AccountsDbContext db, HttpContext http) =>
{
    await policy.EnforceAsync("accounts:close", "account");
    var tenant = tenantAccessor.Current!;
    var acct = await db.Accounts.FirstOrDefaultAsync(a => a.Id == id && a.TenantId == tenant.TenantId);
    if (acct is null) return Results.NotFound();

    acct.Status = "Closed";
    Audit(audit, tenant, http, "accounts:close", $"account/{acct.Id}");
    await db.SaveChangesAsync();   // status change + audit commit together
    return Results.Ok(new { acct.Id, acct.Status });
})
.RequireAuthorization();

app.Run();

record CreateAccount(string AccountNumber, string Holder);
