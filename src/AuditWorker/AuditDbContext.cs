using Microsoft.EntityFrameworkCore;

namespace Platform.AuditWorker;

/// <summary>
/// The audit worker's OWN database — a separate 'audit' database, kept apart from
/// the business data on purpose. Append-only in practice: the worker only ever
/// INSERTs. In production you'd also grant the DB user only INSERT/SELECT (no
/// UPDATE/DELETE) so the store is write-once at the database level.
/// </summary>
public sealed class AuditDbContext : DbContext
{
    public AuditDbContext(DbContextOptions<AuditDbContext> options) : base(options) { }

    public DbSet<AuditRecord> AuditRecords => Set<AuditRecord>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        var e = b.Entity<AuditRecord>();
        e.HasKey(x => x.Sequence);
        e.Property(x => x.Sequence).ValueGeneratedOnAdd();
        e.HasIndex(x => x.EventId).IsUnique();   // enforces dedupe at the DB level
        e.HasIndex(x => x.TenantId);
        e.HasIndex(x => x.SubjectId);
        e.Property(x => x.Hash).HasMaxLength(64);
        e.Property(x => x.PrevHash).HasMaxLength(64);
    }
}
