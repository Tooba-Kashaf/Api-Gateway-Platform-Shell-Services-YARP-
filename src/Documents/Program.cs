using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Platform.Audit.Contracts;
using Platform.Audit.Outbox;
using Platform.Authorization;
using Platform.Documents;

var builder = WebApplication.CreateBuilder(args);
var jwt = builder.Configuration.GetSection("Jwt");

// Swagger / OpenAPI — interactive UI at /swagger. The security definition below
// adds the "Authorize" button so you can paste a JWT and call the endpoints.
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "Documents API", Version = "v1" });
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

// --- Defense in depth: the feature service validates the JWT ITSELF and derives
//     tenant from the signed claim. It never trusts X-Tenant-Id on its own. ---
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

// Shared platform library: tenant context + RBAC enforcement.
builder.Services.AddPlatformAuthorization();

// Persistence (business tables + outbox live together).
builder.Services.AddDbContext<DocsDbContext>(o =>
    o.UseNpgsql(builder.Configuration.GetConnectionString("Documents")));
builder.Services.AddScoped<IOutboxDbContext>(sp => sp.GetRequiredService<DocsDbContext>());
builder.Services.AddScoped<IAuditRecorder, AuditRecorder>();

// Outbox relay: ships committed audit rows to RabbitMQ with publisher confirms.
builder.Services.AddSingleton<IEventPublisher>(_ => new RabbitMqEventPublisher(new RabbitMqOptions
{
    HostName = builder.Configuration["RabbitMq:HostName"] ?? "localhost",
    UserName = builder.Configuration["RabbitMq:UserName"] ?? "guest",
    Password = builder.Configuration["RabbitMq:Password"] ?? "guest",
}));
builder.Services.AddHostedService<OutboxRelay<DocsDbContext>>();

var app = builder.Build();

// Dev convenience: create schema on startup. Use migrations in production.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<DocsDbContext>();
    for (var attempt = 1; ; attempt++)
    {
        try { db.Database.EnsureCreated(); break; }
        catch when (attempt < 15) { Thread.Sleep(TimeSpan.FromSeconds(2)); }
    }
}

// Serve the interactive Swagger UI at /swagger (enabled always here for the demo;
// you'd normally gate this behind app.Environment.IsDevelopment()).
app.UseSwagger();
app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "Documents API v1"));

// Turn a policy denial into a clean 403 instead of a 500. Registered early so it
// wraps the endpoint delegates.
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
app.UsePlatformTenantContext();   // resolve trusted TenantContext from the JWT

app.MapGet("/", () => "Documents feature service.");

// CREATE: enforce RBAC, then write the business row AND the audit event in ONE
// transaction (single SaveChanges) so you can never create a doc without an
// audit trail — even if the broker is down.
app.MapPost("/documents", async (
    CreateDocument input,
    PolicyEnforcer policy,
    ITenantContextAccessor tenantAccessor,
    IAuditRecorder audit,
    DocsDbContext db,
    HttpContext http) =>
{
    await policy.EnforceAsync("documents:create", "document");

    var tenant = tenantAccessor.Current!;
    var doc = new Document
    {
        Id = Guid.NewGuid(),
        TenantId = tenant.TenantId,
        Title = input.Title,
        CreatedBy = tenant.SubjectId,
        CreatedAt = DateTimeOffset.UtcNow,
    };
    db.Documents.Add(doc);

    audit.Record(new AuditEvent
    {
        EventId = Guid.NewGuid(),
        TenantId = tenant.TenantId,
        SubjectId = tenant.SubjectId,
        Action = "documents:create",
        Resource = $"document/{doc.Id}",
        CorrelationId = http.Request.Headers["X-Correlation-ID"],
        OccurredAt = doc.CreatedAt,
        Details = $"{{\"title\":\"{input.Title}\"}}",
    });

    await db.SaveChangesAsync();   // <-- atomic: document + outbox row commit together

    return Results.Created($"/documents/{doc.Id}", new { doc.Id, doc.Title });
})
.RequireAuthorization();

// READ: scoped to the caller's tenant. A bank-a token can never see bank-b docs.
// We also audit the read itself — banks must log who VIEWED data, not just who
// changed it. Same outbox mechanism as the write path.
app.MapGet("/documents", async (
    PolicyEnforcer policy,
    ITenantContextAccessor tenantAccessor,
    IAuditRecorder audit,
    DocsDbContext db,
    HttpContext http) =>
{
    await policy.EnforceAsync("documents:read", "document");
    var tenant = tenantAccessor.Current!;
    var docs = await db.Documents
        .Where(d => d.TenantId == tenant.TenantId)
        .Select(d => new { d.Id, d.Title, d.CreatedBy, d.CreatedAt })
        .ToListAsync();

    audit.Record(new AuditEvent
    {
        EventId = Guid.NewGuid(),
        TenantId = tenant.TenantId,
        SubjectId = tenant.SubjectId,
        Action = "documents:read",
        Resource = "document/list",
        CorrelationId = http.Request.Headers["X-Correlation-ID"],
        OccurredAt = DateTimeOffset.UtcNow,
        Details = $"{{\"count\":{docs.Count}}}",   // how many rows they saw
    });
    await db.SaveChangesAsync();   // no business change on a read — this just commits the audit row

    return Results.Ok(docs);
})
.RequireAuthorization();

app.Run();

record CreateDocument(string Title);
