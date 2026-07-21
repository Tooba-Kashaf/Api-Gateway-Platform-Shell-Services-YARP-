using Microsoft.EntityFrameworkCore;
using Platform.Audit.Outbox;

namespace Platform.Documents;

public sealed class Document
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = default!;
    public string Title { get; set; } = default!;
    public string CreatedBy { get; set; } = default!;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// The feature service's OWN database. It hosts both the business tables and the
/// outbox, which is exactly what makes the audit write atomic with the business
/// write — they share one transaction / one SaveChanges.
/// </summary>
public sealed class DocsDbContext : DbContext, IOutboxDbContext
{
    public DocsDbContext(DbContextOptions<DocsDbContext> options) : base(options) { }

    public DbSet<Document> Documents => Set<Document>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Document>().HasKey(d => d.Id);
        b.Entity<Document>().HasIndex(d => d.TenantId);

        b.Entity<OutboxMessage>().HasKey(o => o.Id);
        b.Entity<OutboxMessage>().HasIndex(o => o.DispatchedAt);
    }
}
