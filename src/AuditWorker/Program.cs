using Microsoft.EntityFrameworkCore;
using Platform.AuditWorker;

var builder = WebApplication.CreateBuilder(args);

// The audit worker's own database (its own 'audit' DB inside the shared Postgres).
var conn = builder.Configuration.GetConnectionString("Audit")
    ?? "Host=localhost;Database=audit;Username=postgres;Password=postgres";
builder.Services.AddDbContext<AuditDbContext>(o => o.UseNpgsql(conn));

// RabbitMQ consumer (unchanged) + the Postgres-backed store.
builder.Services.AddSingleton(new AuditConsumerOptions
{
    HostName = builder.Configuration["RabbitMq:HostName"] ?? "localhost",
    UserName = builder.Configuration["RabbitMq:UserName"] ?? "guest",
    Password = builder.Configuration["RabbitMq:Password"] ?? "guest",
});
builder.Services.AddSingleton<IAuditStore, PostgresAuditStore>();
builder.Services.AddHostedService<AuditConsumer>();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

// Create the 'audit' database + schema on startup (retry until Postgres is ready).
// EnsureCreated creates the database itself if it doesn't exist.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
    for (var attempt = 1; ; attempt++)
    {
        try { db.Database.EnsureCreated(); break; }
        catch when (attempt < 20) { Thread.Sleep(TimeSpan.FromSeconds(2)); }
    }
}

app.UseSwagger();
app.UseSwaggerUI();

app.MapGet("/", () => "Audit service — see /swagger, /audit, /audit/verify");

// Query the audit trail, newest first, with optional filters.
app.MapGet("/audit", async (
    AuditDbContext db,
    string? tenant,
    string? subject,
    string? action,
    int? limit) =>
{
    var q = db.AuditRecords.AsQueryable();
    if (!string.IsNullOrWhiteSpace(tenant))  q = q.Where(r => r.TenantId == tenant);
    if (!string.IsNullOrWhiteSpace(subject)) q = q.Where(r => r.SubjectId == subject);
    if (!string.IsNullOrWhiteSpace(action))  q = q.Where(r => r.Action == action);

    var rows = await q
        .OrderByDescending(r => r.Sequence)
        .Take(limit ?? 100)
        .Select(r => new
        {
            r.Sequence, r.TenantId, r.SubjectId, r.Action, r.Resource,
            r.CorrelationId, r.OccurredAt, r.Details, r.Hash, r.PrevHash
        })
        .ToListAsync();

    return Results.Ok(rows);
});

// Verify the whole chain is intact — recompute every hash and confirm the links.
app.MapGet("/audit/verify", async (AuditDbContext db) =>
{
    var all = await db.AuditRecords.OrderBy(r => r.Sequence).ToListAsync();
    var prev = HashChain.Genesis;
    foreach (var r in all)
    {
        var expected = HashChain.Compute(r, prev);
        if (r.PrevHash != prev || r.Hash != expected)
            return Results.Ok(new { valid = false, brokenAtSequence = r.Sequence, totalRecords = all.Count });
        prev = r.Hash;
    }
    return Results.Ok(new { valid = true, totalRecords = all.Count });
});

app.Run();
